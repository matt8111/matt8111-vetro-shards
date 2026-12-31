# matt8111 Vetro Shards

Shards (plugins) for [Vetro](https://github.com/andrearicci93/vetro) on a rooted Samsung TV.

| Shard | What it does | Permission |
|---|---|---|
| [art-screensaver](plugins/art-screensaver) | When the screensaver starts, opens the Art Mode shortcut (or any app) instead | `exec` |
| [doorbell-pip](plugins/doorbell-pip) | When Home Assistant reports a doorbell ring, shows the camera in a corner of the TV for 80 s with a ding-dong, only while the picture is on; two quick replies with Up/Down and OK; Return closes it | `exec` |
| [openvpn](plugins/openvpn) | OpenVPN on the TV from any provider's `.ovpn` file (PIA and others): kill switch, reconnects by itself, keeps your home DNS, and a message on the TV that stays until you press OK when the VPN drops | `exec` |
| [startup-wallpaper](plugins/startup-wallpaper) | Shows your picture full screen with the Vetro launcher over it (or opens an app) each time the TV is powered on; needs the small app [`StartupWallpaper.wgt`](dist/StartupWallpaper.wgt) | `exec` |

## Install on the TV

1. Download the bundle: open the `.vplugin` in [`dist/`](dist) ([`art-screensaver-1.0.0`](dist/art-screensaver-1.0.0.vplugin),
   [`doorbell-pip-1.2.0`](dist/doorbell-pip-1.2.0.vplugin), [`openvpn-1.0.0`](dist/openvpn-1.0.0.vplugin),
   [`startup-wallpaper-1.1.0`](dist/startup-wallpaper-1.1.0.vplugin)) and choose **Download raw file**.
2. In the Vetro dashboard, open **Vetro Shards** and turn on **Developer mode** (needed for any Shard that
   is not in Vetro's own list).
3. Choose **Install from a file** and pick the `.vplugin`. It installs switched off.
4. Switch it on. Its tab appears inside Vetro Shards.

SHA-256 of each bundle is in [`index.json`](index.json).

### As a Shard list

`index.json` is a Shard list in Vetro's format. Vetro reads a single list, set by the `VETRO_PLUGIN_REGISTRY`
environment variable of its service (default: Vetro's public list). Pointing it at
`https://raw.githubusercontent.com/matt8111/matt8111-vetro-shards/main/index.json` would show these Shards
there instead, but the file install above is the simple route.

## Develop

```
node tests/art-screensaver.test.cjs   # simulated TV; add `npm i acorn` for the ES5 check
node tests/doorbell-pip.test.cjs      # simulated TV
node tests/startup-wallpaper.test.cjs # simulated TV, about 2 minutes
(cd wallpaper-app && zip -X ../dist/StartupWallpaper.wgt config.xml index.html icon.png)   # unsigned app
node scripts/pack.cjs                 # rebuilds dist/ and index.json
```

Shards run on Node 4.4 on older TVs: plain ES5 only. Bump `version` in the manifest before packing an update.

### The doorbell popup program (overlay/)

doorbell-pip's window is a small C# program (`overlay/`), run by the TV's `/usr/bin/dotnet` the way Vetro runs its
launcher. After changing it:

```
sh scripts/build-overlay.sh           # .NET SDK 8+; writes overlay.b64, overlay.sha256, overlay.runtimeconfig.json into the Shard
python3 overlay/tests/fake_camera.py 18085 FRAMES_DIR &       # a folder of .jpg files
dotnet run -c Release --project overlay/tests -- 18085 FRAMES_DIR   # picture reader, layout, Return key
node tests/doorbell-pip.e2e.cjs 18085  # Shard + scripts + program together, with EFL's buffer engine (see the file)
```

To see the window on a desktop: `VETRO_DOORBELL_DESKTOP=1 ELM_DISPLAY=buffer VETRO_DOORBELL_SNAPSHOT=/tmp/w.pam dotnet
overlay/bin/Release/netcoreapp3.1/vetro-doorbell.dll --url http://127.0.0.1:18085/live` writes its pixels after 2.5 s.

### The VPN program (openvpn-client/)

The openvpn Shard's program is a small OpenVPN client in C# (`openvpn-client/`), run by the TV's `/usr/bin/dotnet`. After
changing it:

```
sh scripts/build-openvpn.sh           # .NET SDK 8+; writes program.b64, program.sha256 and the runtimeconfig into the Shard
sudo python3 tests/openvpn/e2e.py openvpn-client/bin/shard "$(command -v dotnet)"   # about 8 minutes; add test names to run only those
node scripts/pack.cjs
```

The tests build a home network and an internet in Linux network namespaces and connect to the real OpenVPN server. They need
root, `openvpn`, `iptables`, `dnsmasq`, `curl`, `openssl` and `node`, use `/tmp/ovtest`, and replace `/opt/vetro-openvpn` on the
machine they run on.
