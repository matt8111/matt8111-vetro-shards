# matt8111 Vetro Shards

Shards (plugins) for [Vetro](https://github.com/andrearicci93/vetro) on a rooted Samsung TV.

| Shard | What it does | Permission |
|---|---|---|
| [art-screensaver](plugins/art-screensaver) | When the screensaver starts, opens the Art Mode shortcut (or any app) instead | `exec` |

## Install on the TV

1. Download the bundle: open [`dist/art-screensaver-1.0.0.vplugin`](dist/art-screensaver-1.0.0.vplugin) and choose
   **Download raw file**.
2. In the Vetro dashboard, open **Vetro Shards** and turn on **Developer mode** (needed for any Shard that
   is not in Vetro's own list).
3. Choose **Install from a file** and pick the `.vplugin`. It installs switched off.
4. Switch it on. Its tab, **Art Screensaver**, appears inside Vetro Shards.

SHA-256 of each bundle is in [`index.json`](index.json).

### As a Shard list

`index.json` is a Shard list in Vetro's format. Vetro reads a single list, set by the `VETRO_PLUGIN_REGISTRY`
environment variable of its service (default: Vetro's public list). Pointing it at
`https://raw.githubusercontent.com/matt8111/matt8111-vetro-shards/main/index.json` would show these Shards
there instead, but the file install above is the simple route.

## Develop

```
node tests/art-screensaver.test.cjs   # simulated TV; add `npm i acorn` for the ES5 check
node scripts/pack.cjs                 # rebuilds dist/ and index.json
```

Shards run on Node 4.4 on older TVs: plain ES5 only. Bump `version` in the manifest before packing an update.
