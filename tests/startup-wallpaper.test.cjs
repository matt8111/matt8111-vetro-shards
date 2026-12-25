// The startup-wallpaper Shard on a simulated TV: node tests/startup-wallpaper.test.cjs
// The real watch.sh runs (under every shell found) against fake vconftool / buxton2ctl / app_launcher commands.
'use strict';
const assert = require('assert'), fs = require('fs'), os = require('os'), path = require('path'), http = require('http');
const { spawn, spawnSync, execFileSync } = require('child_process'), { EventEmitter } = require('events');
const src = path.join(__dirname, '..', 'plugins', 'startup-wallpaper');
const APP = 'StrtWall01.StartupWallpaper', TV = 'org.tizen.tv-viewer', YT = 'com.samsung.tv.cobalt-yt', HOME = 'com.samsung.tv.csfs';
const wait = (ms) => new Promise((r) => setTimeout(r, ms));
let n = 0; const ok = (t) => { n++; console.log('ok  ' + t); };

for (const f of ['index.js']) {
    let acorn = null; try { acorn = require('acorn'); } catch (e) { console.log('--  acorn not installed, ES5 check skipped'); }
    if (acorn) { acorn.parse(fs.readFileSync(path.join(src, f), 'utf8'), { ecmaVersion: 5, sourceType: 'script' }); ok(f + ' is plain ES5'); }
}

function fakeTv(shell, o) {
    const d = fs.mkdtempSync(path.join(os.tmpdir(), 'sw-')), bin = path.join(d, 'bin'), v = path.join(d, 'v');
    fs.mkdirSync(bin); fs.mkdirSync(v);
    const set = (k, x) => fs.writeFileSync(path.join(v, k), String(x)), get = (k) => fs.readFileSync(path.join(v, k), 'utf8');
    const sh = (name, body) => fs.writeFileSync(path.join(bin, name), '#!/bin/sh\nV=' + v + '\n' + body, { mode: 0o755 });
    sh('vconftool', 'case "$2" in *pm/state) echo "$2, value = $(cat $V/pm) (int)";; *source_type) echo "$2, value = $(cat $V/src) (int)";; *fullscreen_appid) echo "$2, value = $(cat $V/front) (string)";; *screensaver_on_off) echo "$2, value = $(cat $V/ss) (bool)";; esac\n');
    if (o.buxton !== false) sh('buxton2ctl', 'case "$3" in *pm/state) echo "[memory] $3 = Int32: $(cat $V/pm)";; *source_type) echo "[memory] $3 = Int32: $(cat $V/src)";; esac\n');
    // steal = how many launches the TV undoes by putting something else in front again
    sh('app_launcher', 'echo "$2" >> $V/launched; [ -f $V/broken ] && exit 1; s=$(cat $V/steal 2>/dev/null || echo 0); if [ "$s" -gt 0 ]; then echo $((s-1)) > $V/steal; else echo "$2" > $V/front; fi\n');
    set('pm', o.pm || 1); set('src', o.src == null ? 0 : o.src); set('front', o.front || TV); set('launched', ''); set('ss', 'False'); set('uptime', (o.uptime || 5000) + '.50 100.0');
    const f = { run: path.join(d, 'run'), conf: path.join(d, 'conf'), closed: path.join(d, 'closed'), dir: path.join(d, 'tmp') };
    fs.writeFileSync(f.run, 'tok\n');
    fs.writeFileSync(f.conf, require(src).internals.watchConf(require(src).internals.settings(o.conf || {}, true)));
    // The Vetro launcher: its pid file, its command pipe, and the file that says it is on screen.
    const dockDir = path.join(d, 'dock'), open = path.join(d, 'dock.open'), cmds = []; fs.mkdirSync(dockDir);
    let pipe = null; const dock = { cmds, open, isOpen: () => fs.existsSync(open), close: () => fs.rmSync(open, { force: true }), deaf: !!o.deaf,
        start: () => { const fifo = path.join(dockDir, 'tvlauncher.fifo'); execFileSync('mkfifo', [fifo]); fs.writeFileSync(path.join(dockDir, 'tvlauncher.pid'), String(process.pid));
            pipe = new (require('net').Socket)({ fd: fs.openSync(fifo, fs.constants.O_RDWR | fs.constants.O_NONBLOCK) });
            pipe.on('data', (b) => String(b).trim().split('\n').forEach((c) => { cmds.push(c); if (dock.deaf) return; if (c === 'show') fs.writeFileSync(open, '1'); else if (c === 'hide') dock.close(); })); } };
    if (o.dock) dock.start();
    const p = spawn(shell, [path.join(src, 'watch.sh'), f.run, f.conf, f.closed, f.dir, 'tok', o.boot ? '1' : '0'],
        { env: { PATH: bin + ':' + process.env.PATH, UPTIME_FILE: path.join(v, 'uptime'), ON_POLL: '0.05', OFF_POLL: '0.05', STEP: '0.05', DOCK_DIR: dockDir, DOCK_OPEN: open, BAR_IDLE: '1' }, stdio: ['ignore', 'pipe', 'pipe'] });
    let err = ''; p.stderr.on('data', (c) => { err += c; });
    const t = { d, set, get, f, p, dock, launches: () => get('launched').trim().split('\n').filter(Boolean), log: () => { try { return fs.readFileSync(path.join(f.dir, 'log'), 'utf8'); } catch (e) { return ''; } }, err: () => err };
    t.sleepWake = async (after) => { set('pm', 4); await wait(500); Object.keys(after || {}).forEach((k) => set(k, after[k])); set('pm', 1); await wait(o.settle || 1300); };
    t.end = async () => { fs.unlinkSync(f.run); await wait(400); assert.notStrictEqual(p.exitCode, null, 'the watcher left'); if (pipe) pipe.destroy(); assert.strictEqual(err, '', 'nothing on stderr: ' + err); fs.rmSync(d, { recursive: true }); };
    return t;
}

async function watcher(shell) {
    const cases = [
        ['standby then on over Live TV opens the wallpaper once', {}, {}, 1],
        ['the same without buxton2ctl', { buxton: false }, {}, 1],
        ['over the HDMI input the TV was on', { src: 13 }, {}, 1],
        ['a player that switches the TV to its input keeps it', { src: 13 }, { src: 14 }, 0, /switched the TV to input 14/],
        ['… unless that is switched off', { src: 13, conf: { keepInput: false } }, { src: 14 }, 1],
        ['over the app Samsung reopens', { front: YT, src: -1 }, {}, 1],
        ['… unless that is switched off', { front: YT, src: -1, conf: { overApps: false } }, {}, 0, /Samsung reopened/],
        ['an app that opened with the TV (a cast) is left alone', {}, { front: YT }, 0, /opened with the TV/],
        ['Art Mode is left alone', {}, { front: 'org.tizen.art-app' }, 0, /left alone, org.tizen.art-app/],
        ['over Samsung Home', { front: HOME }, {}, 1],
        ['paused: nothing', { conf: { armed: false } }, {}, 0, /paused/],
        ['Live TV coming back over it: opened again', { settle: 2500 }, { steal: 1 }, 2, /opening again/],
        ['never more than 3 tries', { settle: 4000 }, { steal: 9 }, 3, /did not come on screen after 3 tries/]
    ];
    for (const [name, o, after, count, re] of cases) {
        const t = fakeTv(shell, o);
        await wait(300);
        assert.deepStrictEqual(t.launches(), [], name + ': nothing while the TV is simply on');
        await t.sleepWake(after);
        assert.strictEqual(t.launches().length, count, name + '\n' + t.log());
        if (count) assert(t.launches().every((x) => x === APP));
        if (re) assert(re.test(t.log()), name + '\n' + t.log());
        await t.end();
        ok(shell + ': ' + name);
    }

    let t = fakeTv(shell, {}); await wait(300); t.set('pm', 3); await wait(300); t.set('pm', 1); await wait(500);
    assert.deepStrictEqual(t.launches(), []); await t.end(); ok(shell + ': Picture Off and back is not a power-on');

    t = fakeTv(shell, {}); await wait(300); t.set('uptime', '9000.00 1.0'); await wait(900);
    assert.strictEqual(t.launches().length, 1, t.log()); assert(/slept for 4000 s/.test(t.log())); await t.end(); ok(shell + ': suspended between two checks counts as standby');

    t = fakeTv(shell, {}); await wait(300); t.set('steal', 0); t.set('pm', 4); await wait(400); t.set('pm', 1); await wait(350);
    fs.writeFileSync(t.f.closed, ''); t.set('front', TV); await wait(1200);
    assert.strictEqual(t.launches().length, 1, t.log()); assert(/closed with the remote/.test(t.log())); await t.end(); ok(shell + ': closed with the remote: not opened again');

    t = fakeTv(shell, {}); await wait(300); t.set('pm', 4); await wait(400); t.set('pm', 1); await wait(350); t.set('front', YT); await wait(1200);
    assert.strictEqual(t.launches().length, 1, t.log()); assert.strictEqual(t.get('front'), YT); await t.end(); ok(shell + ': an app you open right away is left alone');

    t = fakeTv(shell, {}); await wait(300); for (let i = 0; i < 3; i++) { t.set('front', TV); await t.sleepWake(); }
    assert.strictEqual(t.launches().length, 3, t.log()); await t.end(); ok(shell + ': every power-on, not only the first');

    t = fakeTv(shell, { boot: true, uptime: 60 }); await wait(900); assert.strictEqual(t.launches().length, 1, t.log()); assert(/boot: on screen after 0\.0 s/.test(t.log()), t.log()); await t.end(); ok(shell + ': cold boot');
    t = fakeTv(shell, { boot: true, uptime: 60, front: YT }); await wait(900); assert.strictEqual(t.launches().length, 0); await t.end(); ok(shell + ': cold boot with an app already open: left alone');
    t = fakeTv(shell, { boot: true, uptime: 2000 }); await wait(700); assert.strictEqual(t.launches().length, 0); await t.end(); ok(shell + ': long after the boot: nothing');
    t = fakeTv(shell, { boot: false, uptime: 60 }); await wait(700); assert.strictEqual(t.launches().length, 0); await t.end(); ok(shell + ': Shard switched on by hand after a boot: nothing');

    const D = { dock: true };
    t = fakeTv(shell, D); await wait(300); assert.deepStrictEqual(t.dock.cmds, []); await t.sleepWake(); await wait(300);
    assert(t.dock.isOpen(), t.log()); assert(/on screen after[^]*launcher bar open/.test(t.log()), t.log()); const n1 = t.dock.cmds.length;
    await wait(2600); assert(t.dock.isOpen()); assert(t.dock.cmds.length > n1 && t.dock.cmds.length < n1 + 6 && t.dock.cmds.every((c) => c === 'show'), String(t.dock.cmds));
    ok(shell + ': the launcher bar opens over the wallpaper and is kept open');
    const n2 = t.dock.cmds.length; t.dock.close(); await wait(1600); assert.strictEqual(t.dock.cmds.length, n2); assert(/launcher bar closed/.test(t.log())); await t.end(); ok(shell + ': closed with Return, the bar stays closed');

    t = fakeTv(shell, { dock: true, conf: { bar: 'once' } }); await wait(300); await t.sleepWake(); await wait(1800); assert.deepStrictEqual(t.dock.cmds, ['show']); await t.end(); ok(shell + ': bar for 20 seconds: asked for once');
    t = fakeTv(shell, { dock: true, conf: { bar: 'off' } }); await wait(300); await t.sleepWake(); await wait(600); assert.deepStrictEqual(t.dock.cmds, []); assert.strictEqual(t.launches().length, 1); await t.end(); ok(shell + ': bar off: not asked for');
    t = fakeTv(shell, D); await wait(300); await t.sleepWake({ front: 'org.tizen.art-app' }); await wait(500); assert.deepStrictEqual(t.dock.cmds, []); await t.end(); ok(shell + ': no bar where there is no wallpaper');

    t = fakeTv(shell, D); await wait(300); t.set('pm', 4); await wait(400); t.set('pm', 1);
    for (let i = 0; i < 60 && !t.dock.isOpen(); i++) await wait(10);
    assert(t.dock.isOpen()); await wait(120); t.dock.close(); t.set('front', TV); await wait(1500);
    assert.strictEqual(t.launches().length, 1, t.log()); assert(!t.dock.isOpen(), t.log()); assert(/was chosen in the launcher|launcher bar closed/.test(t.log()), t.log()); await t.end(); ok(shell + ': Live TV chosen in the bar right away stays');

    t = fakeTv(shell, D); await wait(300); await t.sleepWake(); await wait(300); t.set('ss', 'True'); await wait(1900); assert.strictEqual(t.dock.cmds[t.dock.cmds.length - 1], 'hide'); assert(!t.dock.isOpen()); await t.end(); ok(shell + ': the screensaver closes the bar');
    t = fakeTv(shell, D); await wait(300); await t.sleepWake(); await wait(300); t.set('pm', 4); await wait(1500); const n3 = t.dock.cmds.length; await wait(1300); assert.strictEqual(t.dock.cmds.length, n3); t.dock.close(); t.set('pm', 1); await wait(1500); assert(t.dock.isOpen(), t.log()); assert(/already on screen/.test(t.log())); await t.end(); ok(shell + ': left alone in standby, back at the next power-on');

    t = fakeTv(shell, { boot: true, uptime: 60 }); await wait(700); assert.strictEqual(t.launches().length, 1); t.dock.start(); await wait(700); assert(t.dock.isOpen(), t.log()); await t.end(); ok(shell + ': cold boot: the bar waits for the launcher to start');
    t = fakeTv(shell, { dock: true, deaf: true }); await wait(300); await t.sleepWake(); await wait(3500); assert(/did not open/.test(t.log()), t.log()); assert(t.dock.cmds.length <= 31); await t.end(); ok(shell + ': a launcher that does not answer is given up on');

    t = fakeTv(shell, { dock: true, front: YT, conf: { armed: false } }); await wait(300); fs.writeFileSync(path.join(t.d, 'show-now'), ''); await wait(1300);
    assert.strictEqual(t.launches().length, 1, t.log()); assert(t.dock.isOpen(), t.log()); assert(!fs.existsSync(path.join(t.d, 'show-now'))); await t.end(); ok(shell + ': "Show it on the TV" runs the same steps');

    t = fakeTv(shell, {}); await wait(300); fs.writeFileSync(t.f.run, 'other\n'); await wait(400); assert.notStrictEqual(t.p.exitCode, null); fs.rmSync(t.d, { recursive: true }); ok(shell + ': leaves for a newer version');
}

function req(method, url, body) {
    const r = new EventEmitter(); r.method = method; r.url = url;
    setImmediate(() => { if (body !== undefined) r.emit('data', Buffer.from(typeof body === 'string' ? body : JSON.stringify(body))); r.emit('end'); });
    return r;
}
function call(p, method, sub, body) {
    return new Promise((resolve) => {
        const res = { writeHead(c, h) { this.code = c; this.h = h; }, end(b) { resolve({ code: this.code, h: this.h, body: /json/.test(this.h['content-type']) ? JSON.parse(b) : b }); } };
        if (p.route(req(method, '/plugins/startup-wallpaper/api/' + sub, body), res, sub) === false) resolve({ code: 404 });
    });
}
const get = (port, u) => new Promise((resolve, reject) => http.get({ host: '127.0.0.1', port, path: u }, (r) => { const c = []; r.on('data', (x) => c.push(x)); r.on('end', () => resolve({ code: r.statusCode, h: r.headers, body: Buffer.concat(c) })); }).on('error', reject));

async function shard() {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'sw-share-')), dir = path.join(root, 'vetro-plugins', 'startup-wallpaper');
    fs.mkdirSync(path.join(root, 'vetro-plugins')); fs.cpSync(src, dir, { recursive: true });
    const factory = require(path.join(dir, 'index.js')), I = factory.internals, port = 20000 + Math.floor(Math.random() * 20000);
    let config = {}, ran = [], alive = true;
    const ctx = { id: 'startup-wallpaper', dir, config: { get: () => JSON.parse(JSON.stringify(config)), set: (c) => { config = JSON.parse(JSON.stringify(c)); return true; } },
        execute: (cmd) => {
            const m = /^echo (\S+) \| base64 -d \| sh$/.exec(cmd), s = m ? Buffer.from(m[1], 'base64').toString() : cmd; ran.push(s);
            if (!alive) return Promise.reject(new Error('Root agent not connected'));
            if (/WATCH\|/.test(s)) return Promise.resolve({ exit_code: 0, stdout: 'WATCH|started\n', stderr: '' });
            if (/RUN\|/.test(s)) return Promise.resolve({ exit_code: 0, stdout: 'RUN|1\nPM|pm=1\nLOG|a\nLOG|b\n', stderr: '' });
            if (s === 'app_launcher -l') return Promise.resolve({ exit_code: 0, stdout: "\t'Startup Wallpaper'\t'" + APP + "'\n\t'YouTube'\t'" + YT + "'\n", stderr: '' });
            return Promise.resolve({ exit_code: 0, stdout: '... successfully launched pid = 12', stderr: '' });
        } };
    let p = factory(ctx, { port, uptime: () => 20 }); p.start(); await wait(100);
    assert(/ '1'/.test(ran[0]) && /systemd-run/.test(ran[0])); assert.strictEqual(p.status().watching, true); ok('starts the watcher in its own unit, as a boot');
    for (const s of ['dash', 'bash']) assert.strictEqual(spawnSync(s, ['-n'], { input: ran[0] }).status, 0); ok('its start script parses');
    const token = fs.readFileSync(path.join(dir, 'run'), 'utf8').trim(); assert(/^sw-1\.1\.0-[0-9a-f]{12}$/.test(token));

    let r = await call(p, 'GET', 'state'); assert.strictEqual(r.body.picture, null); assert.deepStrictEqual(r.body.log, ['b', 'a']);
    assert.strictEqual((await call(p, 'GET', 'picture')).code, 404); assert.strictEqual((await get(port, '/picture')).code, 404);
    const jpg = Buffer.concat([Buffer.from([0xFF, 0xD8, 0xFF, 0xE0]), Buffer.alloc(3000000, 7)]);
    r = await call(p, 'POST', 'picture', { image: 'data:image/jpeg;base64,' + jpg.toString('base64') }); assert.strictEqual(r.code, 200, JSON.stringify(r.body)); assert.strictEqual(r.body.pictureBytes, jpg.length);
    let a = await get(port, '/picture'); assert(a.body.equals(jpg)); assert.strictEqual(a.h['content-type'], 'image/jpeg'); assert.strictEqual(a.h['access-control-allow-origin'], '*'); ok('a 3 MB picture is stored and served to the app');
    for (const bad of ['data:image/jpeg;base64,' + Buffer.alloc(500, 1).toString('base64'), 'data:text/html;base64,AAAA', 'nope', undefined]) assert.strictEqual((await call(p, 'POST', 'picture', { image: bad })).code, 400);
    assert.strictEqual((await call(p, 'POST', 'picture', 'x'.repeat(9e6))).code, 400); assert((await get(port, '/picture')).body.equals(jpg)); ok('anything else is refused and the picture kept');

    r = await call(p, 'POST', 'settings', { closeAfter: 10, fit: 'contain', skip: 'a.b, c.d' }); assert.deepStrictEqual(r.body.settings.skip, ['a.b', 'c.d']);
    a = JSON.parse((await get(port, '/settings')).body); assert.strictEqual(a.closeAfter, 10); assert.strictEqual(a.fit, 'contain'); assert(/^[0-9a-f]{12}$/.test(a.picture));
    assert(/skip a\.b\nskip c\.d/.test(fs.readFileSync(path.join(dir, 'watch.conf'), 'utf8')));
    for (const bad of [{ appId: 'x; rm -rf /' }, { appId: 'a\nskip b' }, { skip: ['$(id)'] }, { closeAfter: -1 }, { fit: 'x' }, { armed: 'yes' }, { bar: 'x' }]) assert.strictEqual((await call(p, 'POST', 'settings', bad)).code, 400, JSON.stringify(bad));
    ok('settings reach the app and the watcher; bad ones are refused');
    await get(port, '/closed'); assert(fs.existsSync(path.join(dir, 'closed'))); ok('"closed" reaches the watcher');
    assert.strictEqual((await call(p, 'POST', 'test', {})).code, 200); assert(fs.existsSync(path.join(dir, 'show-now')));
    assert(/^bar keep$/m.test(fs.readFileSync(path.join(dir, 'watch.conf'), 'utf8')));

    p.stop(); await wait(50); assert(!fs.existsSync(path.join(dir, 'run'))); await assert.rejects(get(port, '/settings')); ok('switching off stops the watcher and the listener');
    // An update: the folder is replaced, config.json kept.
    fs.rmSync(dir, { recursive: true }); fs.cpSync(src, dir, { recursive: true }); ran = []; alive = false;
    p = factory(ctx, { port, uptime: () => 5000 }); p.start(); await wait(100);
    assert.strictEqual(p.status().watching, false); assert((await get(port, '/picture')).body.equals(jpg)); assert.strictEqual((await call(p, 'GET', 'state')).body.watcher.running, false);
    assert.strictEqual(fs.readFileSync(path.join(dir, 'run'), 'utf8').trim(), token); ok('the picture and settings survive an update');
    alive = true; await wait(3300); assert.strictEqual(p.status().watching, true); assert(/ '0'/.test(ran[ran.length - 1])); ok('waits for Vetro\'s root helper, and tries again');
    r = await call(p, 'POST', 'remove-picture', {}); assert.strictEqual(r.body.picture, null); assert.strictEqual(JSON.parse((await get(port, '/settings')).body).picture, ''); ok('the picture can be removed');
    p.stop(); fs.rmSync(root, { recursive: true });
}

(async () => {
    await shard();
    for (const s of ['dash', 'bash']) { try { execFileSync(s, ['-c', 'true']); } catch (e) { console.log('--  no ' + s); continue; } await watcher(s); }
    console.log(n + ' checks passed');
})().catch((e) => { console.error('FAIL ' + (e.stack || e)); process.exit(1); });
