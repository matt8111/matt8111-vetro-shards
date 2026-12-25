'use strict';
// Startup Wallpaper: each time the TV is powered on, a picture of yours comes up full screen (or any app you choose).
// Plain ES5: older TVs run Node 4.4.
//
// Three parts:
//   watch.sh     a small root loop in its own systemd unit, so it survives standby. It sees the power-on, opens the app, and
//                then the Vetro launcher's bar over it (bottom centre, where the launcher always is).
//   the app      StartupWallpaper.wgt (package StrtWall01), installed once like any sideloaded app. It shows the picture.
//                Being a normal app in front, it also stops Live TV's picture and sound, and Home and Return work as usual.
//   this file    the dashboard page, the picture, the settings, and a listener on 127.0.0.1 only that the app reads them from.
//
// What runs as root (ctx.execute): the start and stop of watch.sh, reading its log, and app_launcher -l.
var fs = require('fs'), path = require('path'), crypto = require('crypto');

var VERSION = '1.1.0';
var WALLPAPER_APP = 'StrtWall01.StartupWallpaper';
var PORT = 8197;                                   // the app has the same number
var DIR = '/tmp/vetro-startup-wallpaper', UNIT = 'vetro-startup-wallpaper';
var APP_ID = /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/;
var MAX_BODY = 8 * 1024 * 1024, MAX_LIST = 20, APPS_CACHE_MS = 300000;
var CHECK_MS = 60000, RETRY_MS = 3000;
var DEFAULTS = {
    armed: true,
    appId: WALLPAPER_APP,
    overApps: true,
    keepInput: true,
    bar: 'keep',
    skip: ['org.tizen.art-app', 'org.tizen.ambientapp'],
    fit: 'cover',
    closeAfter: 0
};

function clone(o) { return JSON.parse(JSON.stringify(o)); }
function isObj(o) { return !!o && typeof o === 'object' && !Array.isArray(o); }
function fromB64(s) { return typeof Buffer.from === 'function' && Buffer.from !== Uint8Array.from ? Buffer.from(s, 'base64') : new Buffer(s, 'base64'); }
function toB64(s) { return (typeof Buffer.from === 'function' && Buffer.from !== Uint8Array.from ? Buffer.from(s, 'utf8') : new Buffer(s, 'utf8')).toString('base64'); }
function wrap(script) { return 'echo ' + toB64(script) + ' | base64 -d | sh'; }
function q(s) { return "'" + String(s).replace(/'/g, "'\\''") + "'"; }

// Settings from the page or from config.json: throws on anything invalid when strict, otherwise keeps the default.
function settings(src, strict) {
    var out = clone(DEFAULTS);
    src = isObj(src) ? src : {};
    function fail(msg) { if (strict) throw new Error(msg); }
    ['armed', 'overApps', 'keepInput'].forEach(function (k) {
        if (src[k] == null) return;
        if (typeof src[k] === 'boolean') out[k] = src[k]; else fail(k + ' must be true or false');
    });
    if (src.appId != null) { if (APP_ID.test(String(src.appId))) out.appId = String(src.appId); else fail('That is not a valid app id'); }
    if (src.bar != null) { if (['keep', 'once', 'off'].indexOf(src.bar) >= 0) out.bar = src.bar; else fail('Launcher bar: keep, once or off'); }
    if (src.fit != null) { if (src.fit === 'cover' || src.fit === 'contain') out.fit = src.fit; else fail('Fit: cover or contain'); }
    if (src.closeAfter != null) {
        var n = src.closeAfter;
        if (typeof n === 'number' && n === Math.floor(n) && n >= 0 && n <= 3600) out.closeAfter = n; else fail('Close after: 0 to 3600 seconds');
    }
    if (src.skip != null) {
        var list = typeof src.skip === 'string' ? src.skip.split(/[\s,]+/) : src.skip, ids = [];
        if (!Array.isArray(list)) fail('Leave alone must be a list of app ids');
        else {
            list.forEach(function (id) {
                id = String(id).trim();
                if (!id || ids.indexOf(id) >= 0) return;
                if (APP_ID.test(id)) ids.push(id); else fail('"' + id.slice(0, 60) + '" is not an app id');
            });
            if (ids.length > MAX_LIST) fail('Leave alone: at most ' + MAX_LIST + ' apps');
            out.skip = ids.slice(0, MAX_LIST);
        }
    }
    return out;
}

function watchConf(c) {
    return ['armed ' + (c.armed ? 1 : 0), 'app ' + c.appId, 'overapps ' + (c.overApps ? 1 : 0), 'keepinput ' + (c.keepInput ? 1 : 0), 'bar ' + c.bar]
        .concat(c.skip.map(function (id) { return 'skip ' + id; })).join('\n') + '\n';
}

// True when the pid file names a watcher with this token. /proc is read through tr, as Vetro does.
function aliveTest(token) {
    return 'p=$(cat ' + DIR + '/pid 2>/dev/null); if [ -n "$p" ] && tr "\\000" " " < "/proc/$p/cmdline" 2>/dev/null | grep -q -- ' + q(token) + '; then R=1; else R=0; fi';
}
function ensureScript(p, token, boot) {
    var cmd = [p.watch, p.run, p.conf, p.closed, DIR, token, boot ? '1' : '0'].map(q).join(' ');
    var env = 'HOME=/home/owner XDG_RUNTIME_DIR=/run WAYLAND_DISPLAY=wayland-0';
    return [
        'mkdir -p ' + DIR,
        aliveTest(token),
        'if [ "$R" = 1 ]; then echo "WATCH|running"; exit 0; fi',
        'command -v systemctl >/dev/null 2>&1 && { systemctl stop ' + UNIT + '.service; systemctl reset-failed ' + UNIT + '.service; } >/dev/null 2>&1',
        'if command -v systemd-run >/dev/null 2>&1 && systemd-run --unit=' + UNIT + ' --collect -p StandardOutput=null -p StandardError=null ' +
            '-p Restart=on-failure -p RestartSec=2 /usr/bin/env ' + env + ' /bin/sh ' + cmd + ' >/dev/null 2>&1; then echo "WATCH|started"; ' +
            'else env ' + env + ' setsid nohup /bin/sh ' + cmd + ' </dev/null >/dev/null 2>&1 & echo "WATCH|started-nohup"; fi'
    ].join('\n');
}
function stateScript(token) {
    return [aliveTest(token), 'echo "RUN|$R"', 'echo "PM|$(cat ' + DIR + '/status 2>/dev/null)"', 'tail -n 40 ' + DIR + '/log 2>/dev/null | sed "s/^/LOG|/"', 'true'].join('\n');
}
function parseState(out) {
    var s = { running: false, pm: null, log: [] };
    String(out || '').split('\n').forEach(function (line) {
        var i = line.indexOf('|'), k = line.slice(0, i), v = line.slice(i + 1);
        if (i < 0) return;
        if (k === 'RUN') s.running = v.trim() === '1';
        else if (k === 'PM') s.pm = (/pm=(\d)/.exec(v) || [])[1] || null;
        else if (k === 'LOG') s.log.push(v);
    });
    return s;
}
function parseApps(out) {
    var apps = [], seen = {};
    String(out || '').split('\n').forEach(function (line) {
        var m = /^\s*'([^']*)'\s+'([^']+)'\s*$/.exec(line);
        if (m && APP_ID.test(m[2]) && !seen[m[2]]) { seen[m[2]] = true; apps.push({ name: m[1], appId: m[2] }); }
    });
    return apps.sort(function (a, b) { return a.name.toLowerCase() < b.name.toLowerCase() ? -1 : 1; });
}

// "data:image/jpeg;base64,…" from the page, checked by its first bytes.
function decodeImage(dataUrl) {
    var m = /^data:image\/(jpeg|png);base64,([A-Za-z0-9+\/=]+)$/.exec(String(dataUrl || ''));
    if (!m) throw new Error('That is not a JPEG or PNG picture');
    var b = fromB64(m[2]);
    var jpeg = b.length > 100 && b[0] === 0xFF && b[1] === 0xD8 && b[2] === 0xFF;
    var png = b.length > 100 && b[0] === 0x89 && b[1] === 0x50 && b[2] === 0x4E && b[3] === 0x47;
    if (!jpeg && !png) throw new Error('That is not a JPEG or PNG picture');
    return b;
}
function mimeOf(b) { return b[0] === 0x89 ? 'image/png' : 'image/jpeg'; }

function json(res, body, code, extra) {
    var h = { 'content-type': 'application/json', 'cache-control': 'no-store' };
    Object.keys(extra || {}).forEach(function (k) { h[k] = extra[k]; });
    res.writeHead(code || 200, h);
    res.end(JSON.stringify(body));
}
function readJson(req, cb) {
    var chunks = [], size = 0, done = false;
    req.on('data', function (c) { size += c.length; if (size > MAX_BODY) { if (!done) { done = true; chunks = []; cb(new Error('The picture is too large')); } return; } chunks.push(c); });
    req.on('end', function () {
        if (done) return;
        done = true;
        var p;
        try { p = JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}'); } catch (e) { return cb(new Error('Invalid JSON')); }
        if (!isObj(p)) return cb(new Error('Invalid JSON'));
        cb(null, p);
    });
    req.on('error', function (e) { if (!done) { done = true; cb(e); } });
}

module.exports = function (ctx, deps) {
    deps = deps || {};
    var port = deps.port == null ? PORT : deps.port, uptime = deps.uptime || function () { return process.uptime(); };
    var here = ctx.dir || __dirname;
    var files = { watch: path.join(here, 'watch.sh'), run: path.join(here, 'run'), conf: path.join(here, 'watch.conf'), closed: path.join(here, 'closed'), showNow: path.join(here, 'show-now') };
    // The picture lives next to the Shards folder: an update replaces everything in the Shard's own folder except config.json.
    var dataDir = path.resolve(here, '..', '..', 'vetro-startup-wallpaper');
    var on = false, boot = false, timer = null, cfg = null, token = '', installId = '', picture = null, pictureId = '';
    var server = null, listenError = null, watcher = { ok: false, error: 'Starting' }, apps = null, appsAt = 0;

    function load() {
        var c = {};
        try { c = ctx.config.get(); } catch (e) { c = {}; }
        c = isObj(c) ? c : {};
        cfg = settings(c, false);
        installId = /^[0-9a-f]{12}$/.test(c.installId || '') ? c.installId : '';
        if (!installId) { installId = crypto.randomBytes(6).toString('hex'); save(); }
        token = 'sw-' + VERSION + '-' + installId;
        try { setPicture(fs.readFileSync(path.join(dataDir, 'wallpaper'))); } catch (e) { setPicture(null); }
    }
    function save() {
        var c = clone(cfg);
        c.installId = installId;
        try { return ctx.config.set(c) !== false; } catch (e) { return false; }
    }
    function setPicture(b) { picture = b && b.length ? b : null; pictureId = picture ? crypto.createHash('sha1').update(picture).digest('hex').slice(0, 12) : ''; }
    function storePicture(b) {
        try { fs.mkdirSync(dataDir); } catch (e) { if (e.code !== 'EEXIST') throw e; }
        var file = path.join(dataDir, 'wallpaper');
        fs.writeFileSync(file + '.tmp', b);
        fs.renameSync(file + '.tmp', file);
        setPicture(b);
    }
    function writeWatchFiles() { fs.writeFileSync(files.conf, watchConf(cfg)); fs.writeFileSync(files.run, token + '\n'); }

    // Starts the watcher, and starts it again if it is gone. Vetro's root helper connects some time after a boot or a wake.
    function check() {
        timer = null;
        if (!on) return Promise.resolve();
        return ctx.execute(wrap(ensureScript(files, token, boot)), 20000).then(function (r) {
            var how = (/WATCH\|([a-z-]+)/.exec(r && r.stdout || '') || [])[1];
            watcher = how ? { ok: true, how: how, error: null } : { ok: false, error: String(r && (r.stderr || r.stdout) || 'No answer').trim().slice(0, 200) };
        }, function (e) {
            watcher = { ok: false, error: String(e && e.message || e).slice(0, 200) };
        }).then(function () {
            if (!on || timer) return;
            timer = setTimeout(check, watcher.ok ? CHECK_MS : RETRY_MS);
            if (timer.unref) timer.unref();
        });
    }

    // For the app only: 127.0.0.1, read-only apart from "closed". A Tizen web app needs the CORS header to see the answers.
    function listen() {
        var cors = { 'Access-Control-Allow-Origin': '*' };
        server = require('http').createServer(function (req, res) {
            var url = (req.url || '/').split('?')[0];
            if (req.method !== 'GET') return json(res, { error: 'Not found' }, 404, cors);
            if (url === '/settings') return json(res, { picture: pictureId, fit: cfg.fit, closeAfter: cfg.closeAfter }, 200, cors);
            if (url === '/picture' && picture) {
                res.writeHead(200, { 'content-type': mimeOf(picture), 'content-length': picture.length, 'cache-control': 'no-store', 'Access-Control-Allow-Origin': '*' });
                return res.end(picture);
            }
            if (url === '/closed') { try { fs.writeFileSync(files.closed, ''); } catch (e) { /* the watcher only loses a hint */ } return json(res, { ok: true }, 200, cors); }
            json(res, { error: 'Not found' }, 404, cors);
        });
        server.on('error', function (e) { listenError = e.code === 'EADDRINUSE' ? 'Port ' + port + ' is used by another app' : e.message; });
        server.on('listening', function () { listenError = null; });
        server.listen(port, '127.0.0.1');
    }

    function listApps(force) {
        if (!force && apps && Date.now() - appsAt < APPS_CACHE_MS) return Promise.resolve(apps);
        return ctx.execute('app_launcher -l', 20000).then(function (r) {
            var list = parseApps(r && r.stdout);
            if (!list.length) throw new Error('The app list is not available');
            apps = list; appsAt = Date.now();
            return list;
        });
    }

    function state(tv) {
        return { settings: cfg, picture: pictureId || null, pictureBytes: picture ? picture.length : 0, wallpaperApp: WALLPAPER_APP,
            watcher: { running: tv ? tv.running : watcher.ok, error: tv && tv.running ? null : watcher.error }, tv: tv ? tv.pm : null, listenError: listenError,
            log: tv ? tv.log.slice().reverse() : [] };
    }
    function answer(res) {
        ctx.execute(wrap(stateScript(token)), 10000).then(function (r) { json(res, state(parseState(r && r.stdout))); },
            function (e) { var s = state(null); s.watcher = { running: false, error: String(e && e.message || e).slice(0, 200) }; json(res, s); });
    }

    return {
        start: function () {
            load();
            on = true;
            // Only a service that came up with the TV may treat its first check as a power-on, not one switched on by hand later.
            boot = uptime() < 90;
            try { writeWatchFiles(); } catch (e) { watcher = { ok: false, error: e.message }; }
            listen();
            check();
        },
        stop: function () {
            on = false;
            if (timer) clearTimeout(timer);
            timer = null;
            if (server) { try { server.close(); } catch (e) { /* closed */ } server = null; }
            try { fs.unlinkSync(files.run); } catch (e) { /* gone */ }     // the watcher leaves within two seconds
        },
        status: function () {
            return { armed: !!(cfg && cfg.armed), opens: cfg ? cfg.appId : null, picture: !!picture, watching: watcher.ok };
        },
        route: function (req, res, sub) {
            if (req.method === 'GET') {
                if (sub === 'ui') {
                    var page;
                    try { page = fs.readFileSync(path.join(here, 'ui.html'), 'utf8'); } catch (e) { page = '<!doctype html><p>Page file missing: reinstall this Shard.</p>'; }
                    res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' });
                    res.end(page);
                    return true;
                }
                if (sub === 'state') { answer(res); return true; }
                if (sub === 'picture') {
                    if (!picture) { json(res, { error: 'No picture yet' }, 404); return true; }
                    res.writeHead(200, { 'content-type': mimeOf(picture), 'content-length': picture.length, 'cache-control': 'no-store' });
                    res.end(picture);
                    return true;
                }
                if (sub === 'apps') {
                    listApps(/force/.test(req.url || '')).then(function (l) { json(res, { apps: l }); }, function (e) { json(res, { error: e.message }, 503); });
                    return true;
                }
                return false;
            }
            if (req.method !== 'POST' || ['settings', 'picture', 'remove-picture', 'test'].indexOf(sub) < 0) return false;
            readJson(req, function (err, p) {
                if (err) return json(res, { error: err.message }, 400);
                try {
                    if (sub === 'settings') {
                        var merged = clone(cfg);
                        Object.keys(p).forEach(function (k) { merged[k] = p[k]; });
                        cfg = settings(merged, true);
                        if (!save()) return json(res, { error: 'Settings could not be saved' }, 500);
                        writeWatchFiles();
                        return answer(res);
                    }
                    if (sub === 'picture') { storePicture(decodeImage(p.image)); return answer(res); }
                    if (sub === 'remove-picture') { try { fs.unlinkSync(path.join(dataDir, 'wallpaper')); } catch (e) { /* none */ } setPicture(null); return answer(res); }
                    // "Show it on the TV": the watcher does exactly what it does at a power-on.
                    if (!watcher.ok) return json(res, { error: 'Not ready yet: ' + (watcher.error || 'starting') }, 503);
                    fs.writeFileSync(files.showNow, '');
                    json(res, { ok: true });
                } catch (e) { json(res, { error: e.message }, 400); }
            });
            return true;
        }
    };
};

// For the tests in this repository; the host only calls the factory.
module.exports.internals = { settings: settings, watchConf: watchConf, ensureScript: ensureScript, stateScript: stateScript, parseState: parseState, parseApps: parseApps, decodeImage: decodeImage, DIR: DIR };
