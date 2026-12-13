'use strict';
// Doorbell Popup: when Home Assistant says the doorbell rang, the camera's picture appears in a small window in a corner of
// the TV for a while (80 s by default), over whatever is on screen, HDMI inputs included, and only while the picture is on.
// Return on the remote closes it, and the TV plays a ding-dong when it appears. Up/Down and OK pick one of two quick
// replies, sent to a Home Assistant webhook, which has the doorbell play it. Plain ES5: older TVs run Node 4.4.
//
// The window is drawn by a small .NET program (overlay/ in the repository), run with the TV's own /usr/bin/dotnet the way
// Vetro runs its launcher: an EFL notification window at the top level, like Vetro's volume bar. A Shard bundle holds text
// only, so the program ships as base64 (overlay.b64) with its SHA-256 (overlay.sha256); start() checks it and writes it next
// to this file.
//
// Home Assistant calls  POST http://<tv>:8099/plugins/doorbell-pip/api/ring  with the header X-Doorbell-Token.
// With Vetro's pairing on, that address needs a paired browser: then switch on "Also listen on port" and call
// POST http://<tv>:<port>/ring  instead.
//
// What runs as root (ctx.execute): the power read (buxton2ctl or vconftool, memory/pm/state, as Vetro reads it), the
// until file in /tmp/vetro-doorbell, and the start of the program with systemd-run (or setsid nohup).
var fs = require('fs'), path = require('path'), crypto = require('crypto');

var RUN_DIR = '/tmp/vetro-doorbell';
var UNTIL = RUN_DIR + '/until', PID = RUN_DIR + '/overlay.pid', OVERLAY_LOG = RUN_DIR + '/overlay.log', STARTING = RUN_DIR + '/starting';
var NAME = 'vetro-doorbell';
var MAX_BODY = 16384, MAX_LOG = 30, LAUNCH_GRACE_MS = 6000;
var CORNERS = ['top-right', 'top-left', 'bottom-right', 'bottom-left'];
var SCREENS = ['1920x1080', 'reported', '3840x2160'];
var URL_RE = /^http:\/\/[^\s'"`\\<>]{3,500}$/;
var ASPECT_RE = /^(\d{1,2}(?:\.\d{1,3})?):(\d{1,2}(?:\.\d{1,3})?)$/;
var TOKEN_RE = /^[0-9a-f]{32}$/;
var HA_URL_RE = /^http:\/\/[A-Za-z0-9.\-]+(:\d{1,5})?$/;
var WEBHOOK_RE = /^tv-doorbell-reply-[0-9a-f]{12}$/;
var DEFAULTS = {
    armed: true,
    url: '',
    title: 'Doorbell',
    seconds: 80,
    inches: 8,
    tvInches: 55,
    aspect: '4:3',
    corner: 'top-right',
    margin: 48,
    nudgeX: 0,
    nudgeY: 0,
    screen: '1920x1080',
    fit: 'cover',
    intervalMs: 250,
    onlyWhenOn: true,
    backCloses: true,
    chimeVolume: 70,
    reply1: '',
    reply2: '',
    haUrl: '',
    webhookId: '',
    port: 0,
    token: ''
};

function clone(o) { return JSON.parse(JSON.stringify(o)); }
function isObj(o) { return !!o && typeof o === 'object' && !Array.isArray(o); }
function isNum(v) { return typeof v === 'number' && isFinite(v); }

// Settings from the page or from config.json: throws on anything invalid when strict, otherwise keeps the default.
function settings(src, strict) {
    var out = clone(DEFAULTS);
    src = isObj(src) ? src : {};
    function fail(msg) { if (strict) throw new Error(msg); }
    ['armed', 'onlyWhenOn', 'backCloses'].forEach(function (k) {
        if (src[k] == null) return;
        if (typeof src[k] === 'boolean') out[k] = src[k]; else fail(k + ' must be true or false');
    });
    if (src.url != null) {
        var u = String(src.url).trim();
        if (u === '' || URL_RE.test(u)) out.url = u;
        else fail(/^https:/i.test(u) ? 'Use the http:// address: the popup does not speak https' :
            /^rtsp:/i.test(u) ? 'RTSP is not supported: use an MJPEG or JPEG http:// address (see the examples)' :
            'The camera address must start with http:// and contain no spaces or quotes');
    }
    if (src.title != null) {
        var t = String(src.title).replace(/[\u0000-\u001f\u007f]/g, ' ').trim();
        if (t.length <= 40) out.title = t; else fail('The title is at most 40 characters');
    }
    function num(key, lo, hi, whole, msg) {
        if (src[key] == null) return;
        var v = typeof src[key] === 'string' && src[key].trim() !== '' ? Number(src[key]) : src[key];
        if (isNum(v) && v >= lo && v <= hi && (!whole || v === Math.floor(v))) out[key] = v;
        else fail(msg);
    }
    num('seconds', 5, 900, true, 'Seconds on screen: 5 to 900');
    num('inches', 2, 40, false, 'Popup size: 2 to 40 inches');
    num('tvInches', 20, 120, false, 'TV size: 20 to 120 inches');
    num('margin', 0, 400, true, 'Margin: 0 to 400');
    num('nudgeX', -400, 400, true, 'Nudge: -400 to 400');
    num('nudgeY', -400, 400, true, 'Nudge: -400 to 400');
    num('intervalMs', 100, 5000, true, 'Picture interval: 100 to 5000 ms');
    num('chimeVolume', 0, 100, true, 'Ding-dong volume: 0 (off) to 100');
    if (src.port != null) {
        var p = typeof src.port === 'string' ? Number(src.port || 0) : src.port;
        if (p === 0 || (isNum(p) && p === Math.floor(p) && p >= 1024 && p <= 65535 && p !== 8099)) out.port = p;
        else fail('Port: 0 (off) or 1024 to 65535, not 8099');
    }
    if (src.aspect != null) {
        var m = ASPECT_RE.exec(String(src.aspect).trim());
        if (m && +m[1] > 0 && +m[2] > 0 && +m[1] / +m[2] >= 0.5 && +m[1] / +m[2] <= 3) out.aspect = m[1] + ':' + m[2];
        else fail('Shape: width:height, such as 4:3 or 16:9');
    }
    if (src.corner != null) { if (CORNERS.indexOf(src.corner) >= 0) out.corner = src.corner; else fail('Corner: ' + CORNERS.join(', ')); }
    if (src.screen != null) { if (SCREENS.indexOf(src.screen) >= 0) out.screen = src.screen; else fail('Screen layout: ' + SCREENS.join(', ')); }
    if (src.fit != null) { if (src.fit === 'cover' || src.fit === 'contain') out.fit = src.fit; else fail('Fit: cover or contain'); }
    if (src.token != null) { if (TOKEN_RE.test(String(src.token))) out.token = String(src.token); else fail('Bad token'); }
    ['reply1', 'reply2'].forEach(function (k, i) {
        if (src[k] == null) return;
        var r = String(src[k]).replace(/[\u0000-\u001f\u007f]/g, ' ').trim();
        if (r.length <= 40) out[k] = r; else fail('Reply ' + (i + 1) + ' is at most 40 characters');
    });
    if (src.haUrl != null) {
        var h = String(src.haUrl).trim().replace(/\/+$/, '');
        if (h === '' || HA_URL_RE.test(h)) out.haUrl = h;
        else fail('Home Assistant address: http://, the address and the port, such as http://192.168.1.137:8123');
    }
    if (src.webhookId != null) { if (WEBHOOK_RE.test(String(src.webhookId))) out.webhookId = String(src.webhookId); else fail('Bad webhook id'); }
    return out;
}

function replies(c) { return [c.reply1, c.reply2].filter(function (r) { return !!r; }); }
function replyUrl(c) { return c.haUrl && c.webhookId ? c.haUrl + '/api/webhook/' + c.webhookId : ''; }
function menuRows(c) { return replyUrl(c) ? replies(c).length : 0; }
function menuHeight1080(rows) { return rows <= 0 ? 0 : 10 + rows * 38 + (rows - 1) * 6 + 26 + 4; }

// Where the popup goes, as the program computes it (overlay/src/Geometry.cs), for the page.
function layout(c) {
    var sw = c.screen === '3840x2160' ? 3840 : 1920, sh = c.screen === '3840x2160' ? 2160 : 1080;
    var m = ASPECT_RE.exec(c.aspect) || [0, 4, 3], aspect = +m[1] / +m[2];
    var scale = sh / 1080, ppi = Math.sqrt(sw * sw + sh * sh) / c.tvInches;
    var diag = c.inches * ppi, vw = diag * aspect / Math.sqrt(aspect * aspect + 1), vh = vw / aspect;
    var pad = Math.max(2, Math.round(4 * scale)), margin = Math.round(c.margin * scale), menuH = Math.round(menuHeight1080(menuRows(c)) * scale);
    var fit = Math.min(1, Math.min((sw * 0.9 - 2 * pad) / vw, (sh * 0.9 - 2 * pad - menuH) / vh));
    var w = Math.round(vw * fit), h = Math.round(vh * fit), ww = w + 2 * pad, wh = h + 2 * pad + menuH;
    var right = !/left$/.test(c.corner), bottom = /^bottom/.test(c.corner);
    var x = right ? sw - margin - ww : margin, y = bottom ? sh - margin - wh : margin;
    x = Math.max(0, Math.min(sw - ww, x + c.nudgeX)); y = Math.max(0, Math.min(sh - wh, y + c.nudgeY));
    return { screenW: sw, screenH: sh, picW: w, picH: h, winW: ww, winH: wh, x: x, y: y, menuH: menuH,
        inW: Math.round(w / ppi * 10) / 10, inH: Math.round(h / ppi * 10) / 10, shareOfWidth: Math.round(ww / sw * 100) };
}

function q(s) { return "'" + String(s).replace(/'/g, "'\\''") + "'"; }
function b64(s) {
    var b = typeof Buffer.from === 'function' && Buffer.from !== Uint8Array.from ? Buffer.from(String(s), 'utf8') : new Buffer(String(s), 'utf8');
    return b.toString('base64');
}
function fromB64(s) {
    return typeof Buffer.from === 'function' && Buffer.from !== Uint8Array.from ? Buffer.from(s, 'base64') : new Buffer(s, 'base64');
}
function wrap(script) { return 'echo ' + b64(script) + ' | base64 -d | sh'; }
function sha256(buf) { return crypto.createHash('sha256').update(buf).digest('hex'); }

function overlayArgs(c, seconds) {
    var a = ['--url', c.url, '--title', c.title || ' ', '--until', UNTIL, '--run-dir', RUN_DIR, '--seconds', String(seconds),
        '--tv-inches', String(c.tvInches), '--inches', String(c.inches), '--aspect', c.aspect, '--corner', c.corner,
        '--margin', String(c.margin), '--nudge', c.nudgeX + ',' + c.nudgeY, '--fit', c.fit, '--interval', String(c.intervalMs)];
    if (c.screen !== '1920x1080') a.push('--screen', c.screen);
    if (!c.backCloses) a.push('--no-back');
    a.push('--chime-volume', String(c.chimeVolume));
    var url = replyUrl(c);
    if (url) replies(c).forEach(function (r) { a.push('--reply', r); });
    if (url && replies(c).length) a.push('--reply-url', url);
    return a;
}

// /proc/<pid>/cmdline is read through tr (as Vetro reads it): some greps see a /proc file as empty.
var RUNNING = 'pid=$(cat ' + PID + ' 2>/dev/null); ' +
    'if [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null && tr "\\000" " " < "/proc/$pid/cmdline" 2>/dev/null | grep -q ' + NAME + '; then R=1; else R=0; fi';

// Sets the closing time; starts the program unless it is already on screen (then the new time extends it), or was started
// less than 6 s ago and has not written its pid yet (then it reads the new time when it starts). A popup that was closed
// (Return, dismiss) left 0 in the until file: a ring after that always starts a new one.
function showScript(c, untilSec, seconds, dll, unit) {
    var env = 'HOME=/home/owner XDG_RUNTIME_DIR=/run WAYLAND_DISPLAY=wayland-0 DOTNET_EnableDiagnostics=0';
    var cmd = '/usr/bin/dotnet ' + q(dll) + ' ' + overlayArgs(c, seconds).map(q).join(' ');
    return [
        'mkdir -p ' + RUN_DIR + ' && chmod 700 ' + RUN_DIR,
        'OLD=$(cat ' + UNTIL + ' 2>/dev/null)',
        'printf %s ' + q(untilSec.toFixed(1)) + ' > ' + UNTIL,
        RUNNING,
        'if [ "$R" = 1 ]; then echo "SHOW|extended"; exit 0; fi',
        'S=$(cat ' + STARTING + ' 2>/dev/null); NOW=$(date +%s)',
        'if [ -n "$S" ] && [ "$OLD" != 0 ] && [ $((NOW - S)) -ge 0 ] && [ $((NOW - S)) -lt ' + Math.round(LAUNCH_GRACE_MS / 1000) + ' ]; then echo "SHOW|starting"; exit 0; fi',
        '[ -x /usr/bin/dotnet ] || { echo "SHOW|no-dotnet"; exit 0; }',
        '[ -f ' + q(dll) + ' ] || { echo "SHOW|no-program"; exit 0; }',
        'echo "$NOW" > ' + STARTING,
        'if command -v systemd-run >/dev/null 2>&1 && systemd-run --unit=' + unit + ' --collect -p KillSignal=SIGKILL ' +
            '-p StandardOutput=null -p StandardError=null /usr/bin/env ' + env + ' ' + cmd + ' >/dev/null 2>&1; then echo "SHOW|started"; ' +
            'else env ' + env + ' setsid nohup ' + cmd + ' </dev/null >/dev/null 2>&1 & echo "SHOW|started-nohup"; fi'
    ].join('\n');
}

function closeScript() { return '[ -d ' + RUN_DIR + ' ] && printf 0 > ' + UNTIL + '; ' + RUNNING + '; echo "RUN|$R"'; }

function probeScript(withLog) {
    var lines = [
        'B=/usr/bin/buxton2ctl; if [ -x $B ]; then echo "PB|$($B get memory memory/pm/state 2>/dev/null)"; fi',
        'if command -v vconftool >/dev/null 2>&1; then echo "PV|$(vconftool get memory/pm/state 2>/dev/null)"; fi',
        RUNNING + '; echo "RUN|$R"',
        'if [ -x /usr/bin/dotnet ]; then echo "DOTNET|1"; else echo "DOTNET|0"; fi'
    ];
    if (withLog) lines.push('echo "UNTIL|$(cat ' + UNTIL + ' 2>/dev/null)"', 'tail -n 25 ' + OVERLAY_LOG + ' 2>/dev/null | sed "s/^/LOG|/"');
    return lines.join('\n');
}

// deviced's power state (memory/pm/state), read as Vetro reads it: 1 picture on, 2 dimmed = on; 3 picture off, 4 standby,
// 5 sleep = standby; anything else unknown.
function decodePower(value) {
    var v = value == null ? null : +value;
    return v === 1 || v === 2 ? 'on' : v === 3 || v === 4 || v === 5 ? 'standby' : null;
}

function parseProbe(out) {
    var s = { power: null, powerValue: null, running: null, dotnet: null, until: null, log: [] };
    String(out || '').split('\n').forEach(function (line) {
        var bar = line.indexOf('|');
        if (bar < 0) return;
        var k = line.slice(0, bar), v = line.slice(bar + 1);
        var m;
        if (k === 'PB' && s.powerValue == null && (m = /= Int32: (-?\d+)/.exec(v))) s.powerValue = +m[1];
        else if (k === 'PV' && s.powerValue == null && (m = /value = (-?\d+)/.exec(v))) s.powerValue = +m[1];
        else if (k === 'RUN') s.running = v.trim() === '1';
        else if (k === 'DOTNET') s.dotnet = v.trim() === '1';
        else if (k === 'UNTIL') s.until = v.trim() === '' ? null : +v;
        else if (k === 'LOG') s.log.push(v);
    });
    s.power = decodePower(s.powerValue);
    return s;
}

function parseShow(out) {
    var m = /SHOW\|([a-z-]+)/.exec(String(out || ''));
    return m ? m[1] : null;
}

function sameToken(a, b) {
    a = String(a || ''); b = String(b || '');
    if (!TOKEN_RE.test(b) || a.length !== b.length) return false;
    var d = 0;
    for (var i = 0; i < a.length; i++) d |= a.charCodeAt(i) ^ b.charCodeAt(i);
    return d === 0;
}

function tokenOf(req) {
    var h = req.headers || {};
    if (h['x-doorbell-token']) return String(h['x-doorbell-token']).trim();
    var m = /[?&]token=([0-9a-fA-F]{32})(?:&|$)/.exec(req.url || '');
    return m ? m[1].toLowerCase() : '';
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
        var p, text = Buffer.concat(chunks).toString('utf8').trim();
        try { p = JSON.parse(text || '{}'); } catch (e) { return cb(new Error('Invalid JSON')); }
        if (!isObj(p)) return cb(new Error('Invalid JSON'));
        cb(null, p);
    });
    req.on('error', function (e) { if (!done) { done = true; cb(e); } });
}

module.exports = function (ctx, deps) {
    deps = deps || {};
    var clock = deps.now || function () { return Date.now(); };
    var httpLib = deps.http || null;
    var cfg = null, log = [], rings = 0, page = null;
    var program = { ok: false, error: null, dll: null }, listener = { server: null, port: 0, listening: false, error: null };

    function own(name) {
        var places = [path.join(ctx.dir || '', name), path.join(__dirname, name)];
        for (var i = 0; i < places.length; i++) { try { return fs.readFileSync(places[i]); } catch (e) { /* next */ } }
        throw new Error(name + ' is missing: reinstall this Shard');
    }
    function loadPage() {
        try { return own('ui.html').toString('utf8'); }
        catch (e) { return '<!doctype html><meta charset="utf-8"><p>Page file missing: reinstall this Shard.</p>'; }
    }

    function load() {
        var c = {};
        try { c = ctx.config.get(); } catch (e) { c = {}; }
        c = isObj(c) ? c : {};
        cfg = settings(c, false);
        log = Array.isArray(c.log) ? c.log.slice(-MAX_LOG) : [];
        rings = typeof c.rings === 'number' ? c.rings : 0;
        if (!cfg.token) { cfg.token = crypto.randomBytes(16).toString('hex'); save(); }
        if (!cfg.webhookId) { cfg.webhookId = 'tv-doorbell-reply-' + crypto.randomBytes(6).toString('hex'); save(); }
    }
    function save() {
        var c = clone(cfg);
        c.log = log.slice(-MAX_LOG);
        c.rings = rings;
        try { return ctx.config.set(c) !== false; } catch (e) { return false; }
    }
    function note(entry) { entry.at = clock(); log.push(entry); log = log.slice(-MAX_LOG); save(); return entry; }

    // The program, checked against its SHA-256 and written next to this file (a Shard update replaces the folder, so the
    // check runs at every start; an unchanged file is not written again).
    function install() {
        try {
            var bytes = fromB64(own('overlay.b64').toString('utf8').replace(/\s+/g, ''));
            var want = own('overlay.sha256').toString('utf8').trim();
            if (sha256(bytes) !== want) throw new Error('overlay.b64 is damaged (its SHA-256 does not match overlay.sha256)');
            var dir = path.join(ctx.dir, 'overlay'), dll = path.join(dir, NAME + '.dll'), rc = path.join(dir, NAME + '.runtimeconfig.json');
            try { fs.mkdirSync(dir); } catch (e) { if (e.code !== 'EEXIST') throw e; }
            var same = false;
            try { same = sha256(fs.readFileSync(dll)) === want; } catch (e) { same = false; }
            if (!same) fs.writeFileSync(dll, bytes);
            fs.writeFileSync(rc, own('overlay.runtimeconfig.json'));
            program = { ok: true, error: null, dll: dll, sha256: want };
        } catch (e) {
            program = { ok: false, error: e.message, dll: null };
        }
        return program;
    }

    function probe(withLog) {
        return ctx.execute(wrap(probeScript(withLog)), 10000).then(function (r) { return parseProbe(r && r.stdout); });
    }

    // A ring (from Home Assistant, the extra port, or the page's test button).
    function show(via, seconds) {
        if (!cfg.armed && via !== 'test') return Promise.resolve(note({ via: via, shown: false, why: 'Paused' }));
        if (!cfg.url) return Promise.resolve(note({ via: via, shown: false, why: 'No camera address set' }));
        if (!program.ok && !install().ok) return Promise.resolve(note({ via: via, shown: false, why: program.error }));
        var gate = cfg.onlyWhenOn && via !== 'test';
        return (gate ? probe(false) : Promise.resolve(null)).then(function (p) {
            if (p && p.power === 'standby') return note({ via: via, shown: false, why: 'The TV picture is off', power: p.powerValue });
            var secs = seconds || cfg.seconds, until = clock() / 1000 + secs;
            var script = showScript(cfg, until, secs, program.dll, NAME + '-' + clock());
            return ctx.execute(wrap(script), 15000).then(function (r) {
                var how = parseShow(r && r.stdout);
                rings++;
                var ok = /^(started|started-nohup|extended|starting)$/.test(how || '');
                var why = how === 'no-dotnet' ? 'This TV has no /usr/bin/dotnet' : how === 'no-program' ? 'The program file is missing' :
                    ok ? undefined : 'Unexpected answer: ' + String(r && (r.stderr || r.stdout) || '').slice(0, 120);
                return note({ via: via, shown: ok, how: how || null, why: why, power: p ? p.powerValue : undefined, seconds: secs });
            });
        }).catch(function (e) {
            return note({ via: via, shown: false, why: 'Could not run on the TV: ' + e.message });
        });
    }

    function close(via) {
        return ctx.execute(wrap(closeScript()), 10000).then(function (r) {
            var running = /RUN\|1/.test(r && r.stdout || '');
            return note({ via: via, closed: true, why: running ? 'Closing' : 'Nothing on screen' });
        }, function (e) { return note({ via: via, closed: false, why: e.message }); });
    }

    function result(e) {
        return { shown: !!e.shown, how: e.how || null, reason: e.why || null, closed: e.closed || undefined };
    }

    // The optional listener for Home Assistant when Vetro's pairing is on: POST /ring and POST /dismiss, token required.
    function listen() {
        unlisten();
        if (!cfg.port) return;
        var http = httpLib || require('http');
        var server = http.createServer(function (req, res) {
            try {
                var url = (req.url || '/').split('?')[0];
                if (req.method === 'GET' && url === '/') { res.writeHead(200, { 'content-type': 'text/plain' }); return res.end('Doorbell Popup: POST /ring or /dismiss with X-Doorbell-Token\n'); }
                if (req.method !== 'POST' || (url !== '/ring' && url !== '/dismiss')) return json(res, { error: 'Not found' }, 404);
                if (!sameToken(tokenOf(req), cfg.token)) return json(res, { error: 'Wrong or missing token' }, 401);
                readJson(req, function (err, p) {
                    if (err) return json(res, { error: err.message }, 400);
                    if (url === '/dismiss') return close('port').then(function (e) { json(res, result(e)); });
                    var secs = isNum(p.seconds) && p.seconds >= 5 && p.seconds <= 900 ? Math.round(p.seconds) : 0;
                    show('port', secs).then(function (e) { json(res, result(e)); });
                });
            } catch (e) { try { json(res, { error: e.message }, 500); } catch (e2) { /* gone */ } }
        });
        listener = { server: server, port: cfg.port, listening: false, error: null };
        server.on('error', function (e) { listener.error = e.code === 'EADDRINUSE' ? 'Port ' + cfg.port + ' is in use' : e.message; listener.listening = false; });
        server.on('listening', function () { listener.listening = true; listener.error = null; });
        try { server.listen(cfg.port, '0.0.0.0'); } catch (e) { listener.error = e.message; }
    }
    function unlisten() {
        if (listener.server) { try { listener.server.close(); } catch (e) { /* closed */ } }
        listener = { server: null, port: 0, listening: false, error: null };
    }

    function state(p) {
        return {
            settings: cfg, layout: layout(cfg), log: log.slice().reverse(), rings: rings,
            tv: p ? { power: p.power, powerValue: p.powerValue, running: p.running, dotnet: p.dotnet, until: p.until, overlayLog: p.log } : null,
            program: { ok: program.ok, error: program.error, sha256: program.sha256 || null },
            listener: { port: listener.port, listening: listener.listening, error: listener.error },
            now: clock()
        };
    }

    return {
        start: function () {
            load();
            page = loadPage();
            install();
            listen();
        },
        stop: function () {
            unlisten();
            page = null;
            // A popup on screen closes at its own time.
        },
        status: function () {
            var last = log.length ? log[log.length - 1] : null;
            return { armed: !!(cfg && cfg.armed), rings: rings, last: last ? (last.shown ? 'shown' : last.why || '') : null, program: program.ok };
        },
        route: function (req, res, sub) {
            try {
                if (req.method === 'GET') {
                    if (sub === 'ui') {
                        res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' });
                        res.end(page || loadPage());
                        return true;
                    }
                    if (sub === 'state') {
                        probe(true).then(function (p) { json(res, state(p)); }, function (e) { var s = state(null); s.probeError = e.message; json(res, s); });
                        return true;
                    }
                    return false;
                }
                if (req.method !== 'POST') return false;
                // Home Assistant's routes: the token is required.
                if (sub === 'ring' || sub === 'dismiss') {
                    if (!sameToken(tokenOf(req), cfg.token)) { json(res, { error: 'Wrong or missing token' }, 401); return true; }
                    readJson(req, function (err, p) {
                        if (err) return json(res, { error: err.message }, 400);
                        if (sub === 'dismiss') return close('ha').then(function (e) { json(res, result(e)); });
                        var secs = isNum(p.seconds) && p.seconds >= 5 && p.seconds <= 900 ? Math.round(p.seconds) : 0;
                        show('ha', secs).then(function (e) { json(res, result(e)); });
                    });
                    return true;
                }
                // The page's routes (behind Vetro's own sign-in when pairing is on).
                if (['settings', 'arm', 'test', 'close', 'new-token', 'clear-log', 'reset'].indexOf(sub) < 0) return false;
                readJson(req, function (err, p) {
                    if (err) return json(res, { ok: false, error: err.message }, 400);
                    if (sub === 'settings') {
                        var merged = clone(cfg);
                        Object.keys(p).forEach(function (k) { if (k !== 'token' && k !== 'webhookId') merged[k] = p[k]; });
                        var fresh;
                        try { fresh = settings(merged, true); } catch (e) { return json(res, { ok: false, error: e.message }, 400); }
                        var portChanged = fresh.port !== cfg.port;
                        cfg = fresh;
                        if (!save()) return json(res, { ok: false, error: 'Settings could not be saved' }, 500);
                        if (portChanged) listen();
                        return json(res, state(null));
                    }
                    if (sub === 'arm') { cfg.armed = p.armed !== false; save(); return json(res, state(null)); }
                    if (sub === 'new-token') { cfg.token = crypto.randomBytes(16).toString('hex'); save(); return json(res, state(null)); }
                    if (sub === 'clear-log') { log = []; rings = 0; save(); return json(res, state(null)); }
                    if (sub === 'reset') {
                        var keep = { token: cfg.token, url: cfg.url, title: cfg.title, reply1: cfg.reply1, reply2: cfg.reply2, haUrl: cfg.haUrl, webhookId: cfg.webhookId };
                        cfg = settings(keep, false);
                        save(); listen();
                        return json(res, state(null));
                    }
                    if (sub === 'test') return show('test', 0).then(function (e) { var s = state(null); s.result = result(e); json(res, s); });
                    if (sub === 'close') return close('page').then(function (e) { var s = state(null); s.result = result(e); json(res, s); });
                });
                return true;
            } catch (e) {
                try { json(res, { error: e.message }, 500); } catch (e2) { /* gone */ }
                return true;
            }
        }
    };
};

// For the tests in this repository; the host only calls the factory.
module.exports.internals = { settings: settings, layout: layout, overlayArgs: overlayArgs, replyUrl: replyUrl, menuRows: menuRows, showScript: showScript, closeScript: closeScript,
    probeScript: probeScript, parseProbe: parseProbe, parseShow: parseShow, decodePower: decodePower, sameToken: sameToken, tokenOf: tokenOf,
    q: q, DEFAULTS: DEFAULTS };
