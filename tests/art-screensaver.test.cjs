// Simulates the TV for the art-screensaver Shard: node tests/art-screensaver.test.cjs
// Optional ES5 syntax check when acorn is installed (npm i acorn).
'use strict';
const assert = require('assert'), path = require('path'), fs = require('fs'), { EventEmitter } = require('events');
const dir = path.join(__dirname, '..', 'plugins', 'art-screensaver');
const file = path.join(dir, 'index.js');

try {
    require('acorn').parse(fs.readFileSync(file, 'utf8'), { ecmaVersion: 5, sourceType: 'script' });
    console.log('ok  index.js is plain ES5');
} catch (e) {
    if (e.code === 'MODULE_NOT_FOUND') console.log('--  acorn not installed, ES5 check skipped');
    else { console.error('FAIL ES5: ' + e.message); process.exit(1); }
}

const factory = require(file), I = factory.internals;

function decode(cmd) { const m = /^echo (\S+) \| base64 -d \| sh$/.exec(cmd); return m ? Buffer.from(m[1], 'base64').toString('utf8') : cmd; }

function tv() {
    const t = { flag: 'False', fg: 'com.netflix.app', proc: false, running: ['org.tizen.screen-saver', 'com.netflix.app'], actions: [], now: 1e12, timers: [], config: {} };
    t.ctx = {
        id: 'art-screensaver', dir,
        config: { get: () => JSON.parse(JSON.stringify(t.config)), set: (c) => { t.config = JSON.parse(JSON.stringify(c)); return true; } },
        execute: (cmd) => {
            const s = decode(cmd);
            if (s === 'app_launcher -l') return Promise.resolve({ exit_code: 0, stdout: "\t'Netflix'\t'com.netflix.app'\n\t'Art Mode'\t'ArtLnch001.ArtModeShortcut'\n\t'Art'\t'org.tizen.art-app'\n" });
            if (/SS\|/.test(s)) {
                let out = 'SS|memory/window_system/screensaver_on_off, value = ' + t.flag + ' (bool)\n' +
                    'FG|' + t.fg + '\nPR|' + (t.proc ? 1 : 0) + '\n';
                if (/AP\|/.test(s)) out += t.running.map((id) => 'AP|' + id).join('\n') + '\n';
                return Promise.resolve({ exit_code: 0, stdout: out, stderr: '' });
            }
            t.actions.push(s);
            return Promise.resolve({ exit_code: 0, stdout: '... successfully launched', stderr: '' });
        }
    };
    t.p = factory(t.ctx, { now: () => t.now, later: (fn) => { t.timers.push(fn); return { unref() {} }; }, cancel: () => {} });
    return t;
}
const flush = () => new Promise((r) => setImmediate(r));
async function step(t, ms) { t.now += ms || 3000; const fn = t.timers.shift(); assert(fn, 'a check is scheduled'); fn(); for (let i = 0; i < 6; i++) await flush(); }
function req(method, url, body) {
    const r = new EventEmitter(); r.method = method; r.url = url;
    setImmediate(() => { if (body !== undefined) r.emit('data', Buffer.from(JSON.stringify(body))); r.emit('end'); });
    return r;
}
function call(p, method, sub, body) {
    return new Promise((resolve) => {
        const res = { code: 0, writeHead(c) { this.code = c; }, end(b) { resolve({ code: this.code, body: /^[{[]/.test(b) ? JSON.parse(b) : b }); } };
        const handled = p.route(req(method, '/plugins/art-screensaver/api/' + sub, body), res, sub);
        if (handled === false) resolve({ code: 404, body: null });
    });
}

(async () => {
    // Pure helpers
    assert.deepStrictEqual(I.parseProbe('SS|x, value = True (bool)\nFG|org.tizen.screen-saver\nPR|0\n').flag, true);
    assert.strictEqual(I.parseProbe('SS|x, value = 0 (int)\n').flag, false);
    assert.strictEqual(I.parseProbe('SS|\n').flag, null);
    assert.throws(() => I.settings({ targetAppId: 'bad id;rm' }, true), /not a valid app id/);
    assert.throws(() => I.settings({ dismissKey: 'a b' }, true), /key name/);
    assert.throws(() => I.settings({ signals: { flag: false, process: false, foreground: false, app: false } }, true), /at least one/);
    assert.strictEqual(I.settings({ delayMs: 500, cooldownSeconds: 30, pollSeconds: 2 }, true).delayMs, 500);
    assert.throws(() => I.settings({ pollSeconds: 0 }, true), /1-60/);
    assert.deepStrictEqual(I.settings({ triggerApps: 'a.b, c.d\ne.f' }, true).triggerApps, ['a.b', 'c.d', 'e.f']);
    const act = decode(I.actionScript(I.settings({ targetAppId: 'ArtLnch001.ArtModeShortcut' }, true)));
    assert.strictEqual(act, '/usr/bin/input_keyevent Shift_L >/dev/null 2>&1\nsleep 0.8\napp_launcher -s ArtLnch001.ArtModeShortcut');
    console.log('ok  helpers');

    const t = tv();
    t.p.start();
    for (let i = 0; i < 4; i++) await flush();
    assert.strictEqual(t.config.targetAppId, 'ArtLnch001.ArtModeShortcut', 'picks the Art Mode shortcut on first start');
    console.log('ok  picks the Art Mode shortcut by itself');

    await step(t);                                     // first sample: no screensaver
    assert.strictEqual(t.actions.length, 0);
    t.flag = 'True'; t.fg = 'org.tizen.screen-saver';
    await step(t);                                     // screensaver starts
    assert.strictEqual(t.actions.length, 1, 'opens once when the screensaver starts');
    assert(/app_launcher -s ArtLnch001\.ArtModeShortcut$/.test(t.actions[0]));
    assert.strictEqual(t.config.log[t.config.log.length - 1].from, 'com.netflix.app');
    await step(t);                                     // still on: nothing more
    assert.strictEqual(t.actions.length, 1, 'does not repeat while the screensaver stays on');
    assert.strictEqual(t.config.log[t.config.log.length - 1].after, 'org.tizen.screen-saver', 'logs what is on screen 3 s later');
    t.flag = 'False'; t.fg = 'org.tizen.art-app';
    await step(t);
    await call(t.p, 'POST', 'run', {});                // Open it now, then Art comes on screen
    await step(t);
    assert.strictEqual(t.config.log[t.config.log.length - 1].after, 'org.tizen.art-app', 'logs what came on screen');
    t.actions.pop();
    console.log('ok  opens once per screensaver, logs the result');

    t.flag = 'True'; t.fg = 'org.tizen.screen-saver';
    await step(t, 20000);                              // inside the 90 s cooldown
    assert.strictEqual(t.actions.length, 1);
    assert.strictEqual(t.config.log[t.config.log.length - 1].error, 'Cooldown');
    t.flag = 'False'; t.fg = 'com.netflix.app'; await step(t, 100000);
    t.flag = 'True'; t.fg = 'org.tizen.screen-saver'; await step(t);
    assert.strictEqual(t.actions.length, 2, 'opens again after the cooldown');
    console.log('ok  cooldown');

    // Leave alone
    let r = await call(t.p, 'POST', 'settings', { excludeApps: ['org.jellyfin.tizen'] });
    assert.strictEqual(r.code, 200);
    t.flag = 'False'; t.fg = 'org.jellyfin.tizen'; await step(t, 100000);
    t.flag = 'True'; t.fg = 'org.tizen.screen-saver'; await step(t);
    assert.strictEqual(t.actions.length, 2);
    assert(/Left alone/.test(t.config.log[t.config.log.length - 1].error));
    console.log('ok  leave-alone list');

    // Paused
    await call(t.p, 'POST', 'arm', { armed: false });
    t.flag = 'False'; t.fg = 'com.netflix.app'; await step(t, 100000);
    t.flag = 'True'; await step(t);
    assert.strictEqual(t.actions.length, 2, 'paused: nothing happens');
    await call(t.p, 'POST', 'arm', { armed: true });
    await step(t);
    assert.strictEqual(t.actions.length, 2, 'arming while the screensaver is on does not fire');
    console.log('ok  pause and arm');

    // Only the process signal, dismiss by closing the screensaver app
    await call(t.p, 'POST', 'settings', { signals: { flag: false, process: true, foreground: false, app: false }, dismiss: 'terminate', delayMs: 0 });
    t.flag = 'True'; t.proc = false; t.fg = 'com.netflix.app'; await step(t, 100000); await step(t);
    assert.strictEqual(t.actions.length, 2, 'flag ignored when not counted');
    t.proc = true; await step(t);
    assert.strictEqual(t.actions.length, 3);
    assert.strictEqual(t.actions[2], 'app_launcher -t org.tizen.screen-saver >/dev/null 2>&1\napp_launcher -s ArtLnch001.ArtModeShortcut');
    console.log('ok  signals and dismiss choices');

    // Routes
    r = await call(t.p, 'GET', 'state');
    assert.strictEqual(r.code, 200); assert(r.body.live && Array.isArray(r.body.recent) && r.body.log.length);
    r = await call(t.p, 'POST', 'settings', { targetAppId: 'x;reboot' });
    assert.strictEqual(r.code, 400);
    r = await call(t.p, 'GET', 'apps');
    assert.strictEqual(r.body.apps.length, 3);
    r = await call(t.p, 'GET', 'ui');
    assert(/Art Screensaver/.test(r.body));
    r = await call(t.p, 'POST', 'run', {});
    assert.strictEqual(t.actions.length, 4, 'Open it now');
    assert.strictEqual((await call(t.p, 'GET', 'nope')).code, 404);
    r = await call(t.p, 'POST', 'reset', {});
    assert.strictEqual(r.body.settings.dismiss, 'key'); assert.strictEqual(r.body.settings.targetAppId, 'ArtLnch001.ArtModeShortcut');
    console.log('ok  routes');

    // Starting while the screensaver is already on does not fire
    const u = tv(); u.flag = 'True'; u.fg = 'org.tizen.screen-saver';
    u.p.start(); for (let i = 0; i < 4; i++) await flush();
    await step(u); await step(u);
    assert.strictEqual(u.actions.length, 0);
    u.p.stop();
    assert.deepStrictEqual(u.p.status().armed, true);
    console.log('ok  no action on the first check');
    t.p.stop();
    console.log('\nall tests passed');
})().catch((e) => { console.error('FAIL', e); process.exit(1); });
