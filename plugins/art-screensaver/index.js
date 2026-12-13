'use strict';
// Art Screensaver: when the TV's screensaver starts, open another app instead (by default the Art Mode
// shortcut, package ArtLnch001). Plain ES5: older TVs run Node 4.4.
//
// How the screensaver is noticed (all read-only, the same reads Vetro itself makes):
//   flag        vconftool get memory/window_system/screensaver_on_off   (Vetro's dock checks this before showing)
//   process     pgrep -f 'glscreensaver|spotlight-ss|scm-screensaver'    (Vetro's diagnostics check these)
//   foreground  vconftool get memory/appfw/current_fullscreen_appid is one of the "screensaver apps"
//   app         one of the "screensaver apps" is running (app_launcher -S); off by default, see README
// The Shard acts once on the change from "no screensaver" to "screensaver", never while it stays on.
//
// What it does then (through ctx.execute, as root):
//   dismiss     /usr/bin/input_keyevent <key> (default Shift_L, a key that does nothing on its own),
//               or app_launcher -t <screensaver app>, or nothing
//   launch      app_launcher -s <target app id>
var fs = require('fs'), path = require('path');

var APP_ID = /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/;
var KEY = /^[A-Za-z][A-Za-z0-9_]{0,31}$/;
var MAX_BODY = 16384, MAX_LOG = 30, MAX_RECENT = 12, MAX_LIST = 20, APPS_CACHE_MS = 300000, PAGE_WINDOW_MS = 30000;
var SHORTCUT_PACKAGE = 'ArtLnch001.';
var DEFAULTS = {
    armed: true,
    targetAppId: '',
    targetName: '',
    signals: { flag: true, process: true, foreground: true, app: false },
    triggerApps: ['org.tizen.screen-saver'],
    excludeApps: [],
    dismiss: 'key',
    dismissKey: 'Shift_L',
    delayMs: 800,
    cooldownSeconds: 90,
    pollSeconds: 3
};

function clone(o) { return JSON.parse(JSON.stringify(o)); }
function isObj(o) { return !!o && typeof o === 'object' && !Array.isArray(o); }
function intIn(v, lo, hi, def) { return typeof v === 'number' && v === Math.floor(v) && v >= lo && v <= hi ? v : def; }

function appList(v, name) {
    if (v == null) return [];
    if (typeof v === 'string') v = v.split(/[\s,]+/);
    if (!Array.isArray(v)) throw new Error(name + ' must be a list of app ids');
    var out = [];
    v.forEach(function (id) {
        id = String(id).trim();
        if (!id) return;
        if (!APP_ID.test(id)) throw new Error(name + ': "' + id.slice(0, 60) + '" is not an app id');
        if (out.indexOf(id) < 0) out.push(id);
    });
    if (out.length > MAX_LIST) throw new Error(name + ': at most ' + MAX_LIST + ' apps');
    return out;
}

// Settings from the page or from config.json: throws on anything invalid when strict, otherwise falls back to defaults.
function settings(src, strict) {
    var d = clone(DEFAULTS), out = clone(DEFAULTS);
    src = isObj(src) ? src : {};
    function fail(msg) { if (strict) throw new Error(msg); }
    if (typeof src.armed === 'boolean') out.armed = src.armed;
    if (src.targetAppId != null && src.targetAppId !== '') {
        if (APP_ID.test(String(src.targetAppId))) out.targetAppId = String(src.targetAppId);
        else fail('The app to open is not a valid app id');
    }
    if (typeof src.targetName === 'string') out.targetName = src.targetName.slice(0, 60);
    if (isObj(src.signals)) {
        Object.keys(d.signals).forEach(function (k) { if (typeof src.signals[k] === 'boolean') out.signals[k] = src.signals[k]; });
    }
    try { if (src.triggerApps != null) out.triggerApps = appList(src.triggerApps, 'Screensaver apps'); } catch (e) { fail(e.message); }
    try { if (src.excludeApps != null) out.excludeApps = appList(src.excludeApps, 'Apps to leave alone'); } catch (e) { fail(e.message); }
    if (src.dismiss != null) {
        if (['key', 'terminate', 'none'].indexOf(src.dismiss) >= 0) out.dismiss = src.dismiss;
        else fail('Dismiss must be key, terminate or none');
    }
    if (src.dismissKey != null) {
        if (KEY.test(String(src.dismissKey))) out.dismissKey = String(src.dismissKey);
        else fail('The key name may hold letters, digits and _ only');
    }
    function num(key, lo, hi, msg) {
        if (src[key] == null) return d[key];
        var v = intIn(src[key], lo, hi, null);
        if (v === null) { fail(msg); return d[key]; }
        return v;
    }
    out.delayMs = num('delayMs', 0, 10000, 'Delay must be 0-10000 ms');
    out.cooldownSeconds = num('cooldownSeconds', 10, 3600, 'Cooldown must be 10-3600 s');
    out.pollSeconds = num('pollSeconds', 1, 60, 'Check every 1-60 s');
    var on = out.signals;
    if (strict && !on.flag && !on.process && !on.foreground && !on.app) throw new Error('Pick at least one way to notice the screensaver');
    return out;
}

function b64(s) {
    var b = typeof Buffer.from === 'function' && Buffer.from !== Uint8Array.from ? Buffer.from(String(s), 'utf8') : new Buffer(String(s), 'utf8');
    return b.toString('base64');
}
function wrap(script) { return 'echo ' + b64(script) + ' | base64 -d | sh'; }

function probeScript(withApps) {
    var lines = [
        'v=$(vconftool get memory/window_system/screensaver_on_off 2>/dev/null); echo "SS|$v"',
        'f=$(vconftool get memory/appfw/current_fullscreen_appid 2>/dev/null | sed -n "s/.*value = \\([^ (]*\\).*/\\1/p"); echo "FG|$f"',
        "pgrep -f '[g]lscreensaver|[s]potlight-ss|[s]cm-screensaver' >/dev/null 2>&1 && echo 'PR|1' || echo 'PR|0'"
    ];
    if (withApps) lines.push('app_launcher -S 2>/dev/null | sed -n "s/^[[:space:]]*\\([^[:space:]]*\\)[[:space:]].*/AP|\\1/p"');
    lines.push('true');
    return wrap(lines.join('\n'));
}

function parseProbe(out) {
    var s = { flag: null, flagRaw: '', fg: '', process: false, running: [], apps: false };
    String(out || '').split('\n').forEach(function (line) {
        var i = line.indexOf('|');
        if (i < 0) return;
        var k = line.slice(0, i), v = line.slice(i + 1).trim();
        if (k === 'SS') {
            s.flagRaw = v.slice(0, 120);
            var m = /value = (\S+)/.exec(v);
            s.flag = m ? /^(true|1)$/i.test(m[1]) : null;
        } else if (k === 'FG') s.fg = APP_ID.test(v) ? v : '';
        else if (k === 'PR') s.process = v === '1';
        else if (k === 'AP') { s.apps = true; if (APP_ID.test(v) && s.running.length < 300) s.running.push(v); }
    });
    return s;
}

// Which enabled signals say "screensaver" for this sample. Empty list = no screensaver.
function activeSignals(s, c) {
    var why = [];
    if (c.signals.flag && s.flag === true) why.push('flag');
    if (c.signals.process && s.process) why.push('process');
    if (c.signals.foreground && s.fg && c.triggerApps.indexOf(s.fg) >= 0) why.push('foreground');
    if (c.signals.app && s.running.some(function (id) { return c.triggerApps.indexOf(id) >= 0; })) why.push('app');
    return why;
}

function actionScript(c) {
    var lines = [];
    if (c.dismiss === 'key') lines.push('/usr/bin/input_keyevent ' + c.dismissKey + ' >/dev/null 2>&1');
    else if (c.dismiss === 'terminate') c.triggerApps.forEach(function (id) { lines.push('app_launcher -t ' + id + ' >/dev/null 2>&1'); });
    if (c.dismiss !== 'none' && c.delayMs > 0) lines.push('sleep ' + (c.delayMs / 1000).toFixed(1));
    lines.push('app_launcher -s ' + c.targetAppId);
    return wrap(lines.join('\n'));
}

function parseApps(out) {
    var apps = [], seen = {};
    String(out || '').split('\n').forEach(function (line) {
        var m = /^\s*'([^']*)'\s+'([^']+)'\s*$/.exec(line);
        if (m && APP_ID.test(m[2]) && !seen[m[2]]) { seen[m[2]] = true; apps.push({ name: m[1], appId: m[2] }); }
    });
    return apps.sort(function (a, b) { return a.name.toLowerCase() < b.name.toLowerCase() ? -1 : 1; });
}

// The Art Mode shortcut built earlier: package ArtLnch001, shown as "Art Mode".
function findShortcut(apps) {
    for (var i = 0; i < apps.length; i++) if (apps[i].appId.indexOf(SHORTCUT_PACKAGE) === 0) return apps[i];
    for (var j = 0; j < apps.length; j++) if (apps[j].name === 'Art Mode') return apps[j];
    return null;
}

function json(res, body, code) {
    res.writeHead(code || 200, { 'content-type': 'application/json', 'cache-control': 'no-store' });
    res.end(JSON.stringify(body));
}
function readJson(req, cb) {
    var chunks = [], size = 0, done = false;
    req.on('data', function (c) { size += c.length; if (size > MAX_BODY) { if (!done) { done = true; cb(new Error('Request too large')); } return; } chunks.push(c); });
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
function loadPage(ctx) {
    var places = [path.join(__dirname, 'ui.html'), path.join(ctx.dir || '', 'ui.html')];
    for (var i = 0; i < places.length; i++) { try { return fs.readFileSync(places[i], 'utf8'); } catch (e) { /* next */ } }
    return '<!doctype html><meta charset="utf-8"><p>Page file missing: reinstall this Shard.</p>';
}

module.exports = function (ctx, deps) {
    deps = deps || {};
    var clock = deps.now || function () { return Date.now(); };
    var later = deps.later || setTimeout, cancel = deps.cancel || clearTimeout;
    var on = false, timer = null, page = null, busy = false, firing = false;
    var cfg = null, log = [], fired = 0, lastFireAt = 0, verify = null;
    var sample = null, sampleAt = 0, lastError = null, wasActive = null, beforeFg = '', pageAt = 0;
    var recent = [], apps = null, appsAt = 0;

    function load() {
        var c = {};
        try { c = ctx.config.get(); } catch (e) { c = {}; }
        c = isObj(c) ? c : {};
        cfg = settings(c, false);
        log = Array.isArray(c.log) ? c.log.slice(-MAX_LOG) : [];
        fired = intIn(c.fired, 0, 1e9, 0);
    }
    function save() {
        var c = clone(cfg);
        c.log = log.slice(-MAX_LOG);
        c.fired = fired;
        try { return ctx.config.set(c) !== false; } catch (e) { return false; }
    }
    function note(entry) { entry.at = clock(); log.push(entry); log = log.slice(-MAX_LOG); save(); return entry; }

    function listApps(force) {
        if (!force && apps && clock() - appsAt < APPS_CACHE_MS) return Promise.resolve(apps);
        return ctx.execute('app_launcher -l', 20000).then(function (r) {
            var list = parseApps(r && r.stdout);
            if (!list.length) throw new Error('App list unavailable');
            apps = list; appsAt = clock();
            return list;
        });
    }
    // First run: pick the Art Mode shortcut if it is installed.
    function autoTarget() {
        if (cfg.targetAppId) return Promise.resolve();
        return listApps(false).then(function (list) {
            var hit = findShortcut(list);
            if (hit && on && !cfg.targetAppId) {
                cfg.targetAppId = hit.appId; cfg.targetName = hit.name;
                note({ why: 'setup', ok: true, detail: 'Picked ' + hit.name + ' (' + hit.appId + ') as the app to open' });
            }
        }).catch(function () { /* the page offers the list again */ });
    }

    function fire(why, from) {
        if (firing) return Promise.resolve({ ok: false, error: 'Already running' });
        if (!cfg.targetAppId) {
            note({ why: why, ok: false, error: 'No app chosen to open' });
            return Promise.resolve({ ok: false, error: 'No app chosen to open' });
        }
        firing = true;
        lastFireAt = clock();
        var c = clone(cfg);
        return ctx.execute(actionScript(c), 20000).then(function (r) {
            var ok = !!r && r.exit_code === 0 && !r.timed_out;
            return { ok: ok, error: ok ? null : String((r && (r.stderr || r.stdout)) || ('exit ' + (r && r.exit_code))).trim().slice(0, 200) };
        }, function (e) {
            return { ok: false, error: String(e && e.message || e).slice(0, 200) };
        }).then(function (res) {
            firing = false;
            if (res.ok && why !== 'test') fired++;
            var entry = note({ why: why, from: from || null, appId: c.targetAppId, dismiss: c.dismiss, ok: res.ok, error: res.error });
            verify = { entry: entry, at: clock() };
            return res;
        });
    }

    function remember(fg) {
        if (!fg || (recent.length && recent[0].appId === fg)) return;
        recent.unshift({ appId: fg, at: clock() });
        recent = recent.slice(0, MAX_RECENT);
    }

    function tick() {
        if (busy) return Promise.resolve();
        busy = true;
        var withApps = cfg.signals.app || clock() - pageAt < PAGE_WINDOW_MS;
        return ctx.execute(probeScript(withApps), 10000).then(function (r) {
            if (!r || r.timed_out) throw new Error('The check timed out');
            var s = parseProbe(r.stdout);
            sample = s; sampleAt = clock(); lastError = null;
            remember(s.fg);
            // What is on screen after a launch, a few seconds later, for the log.
            if (verify && clock() - verify.at >= 2500) {
                verify.entry.after = s.fg || null;
                verify = null;
                save();
            }
            var why = activeSignals(s, cfg), active = why.length > 0, before = wasActive;
            wasActive = active;
            if (!active && s.fg) beforeFg = s.fg;
            // Only the change from off to on counts; the first sample after starting never fires.
            if (!active || before !== false || !cfg.armed) return;
            if (clock() - lastFireAt < cfg.cooldownSeconds * 1000) { note({ why: 'screensaver', ok: false, skipped: true, error: 'Cooldown' }); return; }
            if (s.fg && s.fg === cfg.targetAppId) return;
            if (beforeFg && cfg.excludeApps.indexOf(beforeFg) >= 0) { note({ why: 'screensaver', from: beforeFg, ok: false, skipped: true, error: 'Left alone: ' + beforeFg }); return; }
            return fire('screensaver (' + why.join(', ') + ')', beforeFg || null);
        }).catch(function (e) {
            lastError = String(e && e.message || e).slice(0, 200);
        }).then(function () { busy = false; }, function () { busy = false; });
    }

    function loop() {
        timer = null;
        if (!on) return;
        tick().then(next, next);
    }
    function next() {
        if (!on || timer) return;
        timer = later(loop, cfg.pollSeconds * 1000);
        if (timer && timer.unref) timer.unref();
    }

    function state() {
        var s = sample;
        return {
            now: clock(),
            settings: cfg,
            fired: fired,
            live: s ? {
                at: sampleAt,
                flag: s.flag, flagRaw: s.flagRaw, process: s.process, fg: s.fg || null,
                triggerRunning: s.apps ? s.running.filter(function (id) { return cfg.triggerApps.indexOf(id) >= 0; }) : null,
                active: activeSignals(s, cfg)
            } : null,
            error: lastError,
            cooldownLeft: Math.max(0, Math.ceil((lastFireAt + cfg.cooldownSeconds * 1000 - clock()) / 1000)),
            recent: recent,
            log: log.slice().reverse()
        };
    }

    return {
        start: function () {
            load();
            page = loadPage(ctx);
            on = true; busy = false; firing = false; wasActive = null; sample = null; verify = null;
            autoTarget();
            next();
        },
        stop: function () {
            on = false;
            if (timer) cancel(timer);
            timer = null; page = null; verify = null;
        },
        status: function () {
            return {
                armed: !!(cfg && cfg.armed),
                opens: cfg ? (cfg.targetName || cfg.targetAppId || 'not chosen') : null,
                screensaver: sample && cfg ? activeSignals(sample, cfg).length > 0 : null,
                fired: fired
            };
        },
        route: function (req, res, sub) {
            if (req.method === 'GET') {
                if (sub === 'ui') {
                    res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' });
                    res.end(page || loadPage(ctx));
                    return true;
                }
                if (sub === 'state') { pageAt = clock(); json(res, state()); return true; }
                if (sub === 'apps') {
                    listApps(/force/.test(req.url || '')).then(function (l) { json(res, { apps: l }); }, function (e) { json(res, { ok: false, error: e.message }, 503); });
                    return true;
                }
                return false;
            }
            if (req.method !== 'POST' || ['settings', 'arm', 'run', 'reset', 'clear-log'].indexOf(sub) < 0) return false;
            readJson(req, function (err, p) {
                if (err) return json(res, { ok: false, error: err.message }, 400);
                if (sub === 'settings') {
                    var merged = clone(cfg);
                    Object.keys(p).forEach(function (k) { if (k !== 'log' && k !== 'fired') merged[k] = p[k]; });
                    var fresh;
                    try { fresh = settings(merged, true); } catch (e) { return json(res, { ok: false, error: e.message }, 400); }
                    var pollChanged = fresh.pollSeconds !== cfg.pollSeconds;
                    cfg = fresh;
                    if (!save()) return json(res, { ok: false, error: 'Settings could not be saved' }, 500);
                    if (pollChanged && timer) { cancel(timer); timer = null; loop(); }
                    return json(res, state());
                }
                if (sub === 'arm') {
                    cfg.armed = p.armed !== false;
                    wasActive = null;
                    save();
                    return json(res, state());
                }
                if (sub === 'run') {
                    fire('test', sample && sample.fg || null).then(function () { json(res, state()); });
                    return;
                }
                if (sub === 'clear-log') { log = []; save(); return json(res, state()); }
                if (sub === 'reset') {
                    cfg = clone(DEFAULTS); log = []; fired = 0; lastFireAt = 0; wasActive = null;
                    save();
                    autoTarget().then(function () { json(res, state()); });
                    return;
                }
            });
            return true;
        }
    };
};

// For the tests in this repository; the host only calls the factory.
module.exports.internals = { settings: settings, parseProbe: parseProbe, activeSignals: activeSignals, actionScript: actionScript, probeScript: probeScript, parseApps: parseApps, findShortcut: findShortcut };
