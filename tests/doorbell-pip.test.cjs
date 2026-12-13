// Simulates the TV for the doorbell-pip Shard: node tests/doorbell-pip.test.cjs
// Optional ES5 syntax check when acorn is installed (npm i acorn).
'use strict';
const assert = require('assert'), path = require('path'), fs = require('fs'), os = require('os'), http = require('http');
const { EventEmitter } = require('events');
const src = path.join(__dirname, '..', 'plugins', 'doorbell-pip');

for (const f of ['index.js']) {
    try {
        require('acorn').parse(fs.readFileSync(path.join(src, f), 'utf8'), { ecmaVersion: 5, sourceType: 'script' });
        console.log('ok  ' + f + ' is plain ES5');
    } catch (e) {
        if (e.code === 'MODULE_NOT_FOUND') console.log('--  acorn not installed, ES5 check skipped');
        else { console.error('FAIL ES5 ' + f + ': ' + e.message); process.exit(1); }
    }
}
try {
    const html = fs.readFileSync(path.join(src, 'ui.html'), 'utf8');
    require('acorn').parse(/<script>([\s\S]*)<\/script>/.exec(html)[1], { ecmaVersion: 5 });
    console.log('ok  page script is plain ES5');
} catch (e) { if (e.code !== 'MODULE_NOT_FOUND') { console.error('FAIL page ES5: ' + e.message); process.exit(1); } }

const factory = require(path.join(src, 'index.js')), I = factory.internals;

// ---------- pure helpers ----------
assert.strictEqual(I.settings({}, true).seconds, 80);
assert.strictEqual(I.settings({}, true).corner, 'top-right');
assert.strictEqual(I.settings({}, true).inches, 8);
assert.strictEqual(I.settings({}, true).backCloses, true);
assert.throws(() => I.settings({ url: 'https://cam/x' }, true), /http:\/\/ address/);
assert.throws(() => I.settings({ url: 'rtsp://cam/x' }, true), /RTSP is not supported/);
assert.throws(() => I.settings({ url: "http://cam/x'; reboot" }, true), /no spaces or quotes/);
assert.strictEqual(I.settings({ url: ' http://10.0.0.5:1984/api/stream.mjpeg?src=doorbell ' }, true).url, 'http://10.0.0.5:1984/api/stream.mjpeg?src=doorbell');
assert.throws(() => I.settings({ port: 8099 }, true), /not 8099/);
assert.strictEqual(I.settings({ port: '8097' }, true).port, 8097);
assert.throws(() => I.settings({ aspect: '4x3' }, true), /width:height/);
assert.strictEqual(I.settings({ aspect: '16:9' }, true).aspect, '16:9');
assert.throws(() => I.settings({ seconds: 2 }, true), /5 to 900/);
assert.strictEqual(I.settings({ seconds: 2 }, false).seconds, 80, 'lenient load keeps the default');
assert.throws(() => I.settings({ title: 'x'.repeat(41) }, true), /40/);
assert.strictEqual(I.settings({}, true).chimeVolume, 70);
assert.strictEqual(I.settings({ chimeVolume: 0 }, true).chimeVolume, 0, '0 turns the ding-dong off');
assert.throws(() => I.settings({ chimeVolume: 101 }, true), /0 \(off\) to 100/);
assert.throws(() => I.settings({ haUrl: 'https://ha:8123' }, true), /Home Assistant address/);
assert.strictEqual(I.settings({ haUrl: ' http://192.168.1.137:8123/ ' }, true).haUrl, 'http://192.168.1.137:8123', 'trailing slash dropped');
assert.throws(() => I.settings({ reply1: 'x'.repeat(41) }, true), /Reply 1 is at most 40/);
assert.throws(() => I.settings({ webhookId: 'nope' }, true), /webhook/);
console.log('ok  settings');

const withMenu = I.settings({ reply1: 'Coming!', reply2: 'Please leave it at the door', haUrl: 'http://192.168.1.137:8123', webhookId: 'tv-doorbell-reply-0123456789ab' }, true);
assert.strictEqual(I.replyUrl(withMenu), 'http://192.168.1.137:8123/api/webhook/tv-doorbell-reply-0123456789ab');
let margs = I.overlayArgs(withMenu, 80);
assert.deepStrictEqual(margs.slice(margs.indexOf('--reply')), ['--reply', 'Coming!', '--reply', 'Please leave it at the door', '--reply-url', 'http://192.168.1.137:8123/api/webhook/tv-doorbell-reply-0123456789ab']);
assert(I.overlayArgs(I.settings({ reply1: 'Coming!' }, false), 80).indexOf('--reply') < 0, 'no menu without a Home Assistant address');
const only2 = I.settings({ reply2: 'Later', haUrl: 'http://ha:8123', webhookId: 'tv-doorbell-reply-0123456789ab' }, true);
assert.deepStrictEqual(I.overlayArgs(only2, 80).filter((a, i, all) => all[i - 1] === '--reply'), ['Later'], 'an empty reply 1 is left out');
const LM = I.layout(I.settings({ inches: 24, reply1: 'a', reply2: 'b', haUrl: 'http://ha:8123', webhookId: 'tv-doorbell-reply-0123456789ab' }, true));
assert.deepStrictEqual([LM.picW, LM.picH, LM.winW, LM.winH, LM.x, LM.y], [769, 577, 777, 707, 1095, 48], 'same as the program with the menu (StreamTests: 777x707+1095+48)');
console.log('ok  quick replies: settings, arguments, layout with the menu');
const L = I.layout(I.settings({}, false));
assert.deepStrictEqual([L.picW, L.picH, L.winW, L.winH, L.x, L.y], [256, 192, 264, 200, 1608, 48], 'same as the program (Geometry.cs)');
assert.strictEqual(L.inW, 6.4); assert.strictEqual(L.inH, 4.8);
const L4 = I.layout(I.settings({ screen: '3840x2160' }, false));
assert.deepStrictEqual([L4.picW, L4.picH, L4.x + L4.winW], [513, 385, 3840 - 96]);
const Lb = I.layout(I.settings({ corner: 'bottom-left', aspect: '16:9', margin: 20, nudgeX: 5, nudgeY: -5 }, false));
assert.deepStrictEqual([Lb.x, Lb.y + Lb.winH, Lb.picW], [25, 1080 - 25, 279]);
console.log('ok  layout matches the program');

let args = I.overlayArgs(I.settings({ url: 'http://a/b', screen: 'reported', backCloses: false }, false), 80);
assert(args.indexOf('--no-back') >= 0 && args[args.indexOf('--screen') + 1] === 'reported' && args[args.indexOf('--seconds') + 1] === '80');
args = I.overlayArgs(I.settings({ url: 'http://a/b' }, false), 80);
assert(args.indexOf('--no-back') < 0 && args.indexOf('--screen') < 0);
assert.strictEqual(I.q("it's"), "'it'\\''s'");
console.log('ok  program arguments');

let p = I.parseProbe('PB|[memory] memory/pm/state = Int32: 1\nPV|memory/pm/state, value = 3 (int)\nRUN|0\nDOTNET|1\nUNTIL|1765600000.5\nLOG|12:00 start\nLOG|12:01 first picture\n');
assert.deepStrictEqual([p.power, p.powerValue, p.running, p.dotnet, p.until, p.log.length], ['on', 1, false, true, 1765600000.5, 2]);
p = I.parseProbe('PV|memory/pm/state, value = 4 (int)\nRUN|1\n');
assert.deepStrictEqual([p.power, p.running], ['standby', true]);
assert.strictEqual(I.parseProbe('PB|\nRUN|0').power, null, 'unreadable power is unknown');
assert.strictEqual(I.decodePower(2), 'on'); assert.strictEqual(I.decodePower(3), 'standby'); assert.strictEqual(I.decodePower(9), null);
console.log('ok  probe and power decoding (buxton2ctl and vconftool)');

const tok = '0123456789abcdef0123456789abcdef';
assert(I.sameToken(tok, tok) && !I.sameToken(tok.slice(0, 31) + '0', tok) && !I.sameToken('', tok));
assert.strictEqual(I.tokenOf({ headers: { 'x-doorbell-token': tok }, url: '/' }), tok);
assert.strictEqual(I.tokenOf({ headers: {}, url: '/ring?token=' + tok.toUpperCase() }), tok);
console.log('ok  token');

// The generated shell scripts parse (sh -n) and quote the address safely.
const cp = require('child_process');
const script = I.showScript(I.settings({ url: 'http://h:1984/api/stream.mjpeg?src=door&x=1', title: "Bob's door" }, false), 1765600000, 80, '/opt/x/vetro-doorbell.dll', 'vetro-doorbell-1', true);
cp.execFileSync('sh', ['-n', '-c', script]);
assert(script.indexOf("'http://h:1984/api/stream.mjpeg?src=door&x=1'") >= 0 && script.indexOf("'Bob'\\''s door'") >= 0);
cp.execFileSync('sh', ['-n', '-c', I.probeScript(true)]);
cp.execFileSync('sh', ['-n', '-c', I.closeScript()]);
console.log('ok  scripts parse with sh -n');

// ---------- the Shard on a simulated TV ----------
function decode(cmd) { const m = /^echo (\S+) \| base64 -d \| sh$/.exec(cmd); return m ? Buffer.from(m[1], 'base64').toString('utf8') : cmd; }

function copyPlugin() {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'doorbell-pip-'));
    for (const f of fs.readdirSync(src)) fs.copyFileSync(path.join(src, f), path.join(dir, f));
    return dir;
}

function tv(opts) {
    opts = opts || {};
    const t = { power: 1, running: false, dotnet: true, until: null, scripts: [], now: 1765600000000, config: opts.config || {} };
    t.dir = copyPlugin();
    t.ctx = {
        id: 'doorbell-pip', dir: t.dir,
        config: { get: () => JSON.parse(JSON.stringify(t.config)), set: (c) => { t.config = JSON.parse(JSON.stringify(c)); return true; } },
        execute: (cmd) => {
            const s = decode(cmd);
            t.scripts.push(s);
            if (/PB\|/.test(s)) {
                return Promise.resolve({ exit_code: 0, stdout: 'PB|[memory] memory/pm/state = Int32: ' + t.power + '\nRUN|' + (t.running ? 1 : 0) +
                    '\nDOTNET|' + (t.dotnet ? 1 : 0) + '\nUNTIL|' + (t.until == null ? '' : t.until) + '\nLOG|start\n' });
            }
            if (/SHOW\|/.test(s)) {   // the script's logic, on the simulated state
                const old = t.until;
                t.until = +/printf %s '([\d.]+)'/.exec(s)[1];
                if (t.running) return Promise.resolve({ exit_code: 0, stdout: 'SHOW|extended\n' });
                if (t.startedAt != null && old !== 0 && t.now - t.startedAt < 6000) return Promise.resolve({ exit_code: 0, stdout: 'SHOW|starting\n' });
                if (!t.dotnet) return Promise.resolve({ exit_code: 0, stdout: 'SHOW|no-dotnet\n' });
                t.running = true; t.launched = s; t.startedAt = t.now;
                return Promise.resolve({ exit_code: 0, stdout: 'SHOW|started\n' });
            }
            if (/printf 0/.test(s)) { t.until = 0; return Promise.resolve({ exit_code: 0, stdout: 'RUN|' + (t.running ? 1 : 0) + '\n' }); }
            return Promise.reject(new Error('unexpected script: ' + s.slice(0, 80)));
        }
    };
    t.p = factory(t.ctx, { now: () => t.now });
    return t;
}
function req(method, url, body, headers) {
    const r = new EventEmitter(); r.method = method; r.url = url; r.headers = headers || {};
    setImmediate(() => { if (body !== undefined) r.emit('data', Buffer.from(typeof body === 'string' ? body : JSON.stringify(body))); r.emit('end'); });
    return r;
}
function call(p, method, sub, body, headers) {
    return new Promise((resolve) => {
        const res = { code: 0, writeHead(c) { this.code = c; }, end(b) { resolve({ code: this.code, body: /^[{[]/.test(b) ? JSON.parse(b) : b }); } };
        const handled = p.route(req(method, '/plugins/doorbell-pip/api/' + sub, body, headers), res, sub);
        if (handled === false) resolve({ code: 404, body: null });
    });
}

(async () => {
    const t = tv();
    t.p.start();
    const token = t.config.token;
    assert(/^[0-9a-f]{32}$/.test(token), 'a token is made at the first start');
    assert(/^tv-doorbell-reply-[0-9a-f]{12}$/.test(t.config.webhookId), 'and a webhook id');
    const dll = path.join(t.dir, 'overlay', 'vetro-doorbell.dll');
    assert(fs.existsSync(dll) && fs.existsSync(path.join(t.dir, 'overlay', 'vetro-doorbell.runtimeconfig.json')), 'the program is written next to the Shard');
    const crypto = require('crypto');
    assert.strictEqual(crypto.createHash('sha256').update(fs.readFileSync(dll)).digest('hex'), fs.readFileSync(path.join(src, 'overlay.sha256'), 'utf8').trim());
    assert.strictEqual(fs.readFileSync(dll).slice(0, 2).toString(), 'MZ', 'a .NET assembly');
    console.log('ok  start: token made, program checked and written');

    const H = { 'x-doorbell-token': token };
    let r = await call(t.p, 'POST', 'ring', {});
    assert.strictEqual(r.code, 401, 'no token');
    r = await call(t.p, 'POST', 'ring', {}, { 'x-doorbell-token': '0'.repeat(32) });
    assert.strictEqual(r.code, 401, 'wrong token');
    r = await call(t.p, 'POST', 'ring', '', H);
    assert.deepStrictEqual([r.code, r.body.shown, r.body.reason], [200, false, 'No camera address set']);
    console.log('ok  ring needs the token and an address');

    r = await call(t.p, 'POST', 'settings', { url: 'http://192.168.1.10:1984/api/stream.mjpeg?src=doorbell', title: 'Front door' });
    assert.strictEqual(r.code, 200);
    r = await call(t.p, 'POST', 'settings', { token: 'f'.repeat(32), url: 'https://x' });
    assert.strictEqual(r.code, 400, 'a bad address is refused');
    assert.strictEqual(t.config.token, token, 'the page cannot set the token');
    const hookId = t.config.webhookId;
    r = await call(t.p, 'POST', 'settings', { webhookId: 'tv-doorbell-reply-ffffffffffff' });
    assert.strictEqual(t.config.webhookId, hookId, 'nor the webhook id');

    t.power = 4;
    r = await call(t.p, 'POST', 'ring', '', H);
    assert.deepStrictEqual([r.body.shown, r.body.reason], [false, 'The TV picture is off']);
    assert(!t.scripts.some((s) => /SHOW\|/.test(s)), 'nothing started while the picture is off');
    t.power = 3;   // Picture Off
    r = await call(t.p, 'POST', 'ring', '', H);
    assert.strictEqual(r.body.shown, false);
    console.log('ok  standby and Picture Off: nothing shown');

    t.power = 1;
    r = await call(t.p, 'POST', 'ring', '', H);
    assert.deepStrictEqual([r.body.shown, r.body.how], [true, 'started']);
    assert.strictEqual(t.until, 1765600000 + 80, 'closes 80 s later');
    assert(t.launched.indexOf("'--url' 'http://192.168.1.10:1984/api/stream.mjpeg?src=doorbell'") >= 0);
    assert(t.launched.indexOf("'--title' 'Front door'") >= 0 && t.launched.indexOf('--no-back') < 0, 'Return closes it by default');
    assert(t.launched.indexOf("'--chime-volume' '70'") >= 0, 'the ding-dong at its default volume');
    assert(t.launched.indexOf(dll) >= 0 && /systemd-run --unit=vetro-doorbell-\d+ --collect/.test(t.launched) && /setsid nohup/.test(t.launched));
    assert(/OLD=\$\(cat \/tmp\/vetro-doorbell\/until/.test(t.launched) && /> \/tmp\/vetro-doorbell\/starting/.test(t.launched));
    console.log('ok  picture on: started for 80 s with systemd-run (setsid nohup as the fallback)');

    t.now += 2000;
    r = await call(t.p, 'POST', 'ring', '', H);
    assert.deepStrictEqual([r.body.shown, r.body.how], [true, 'extended']);
    assert.strictEqual(t.until, 1765600002 + 80, 'a second ring moves the closing time');
    t.running = false; t.now += 1000;
    r = await call(t.p, 'POST', 'ring', '', H);
    assert.strictEqual(r.body.how, 'starting', 'while the first program is still starting no second one is started');
    await call(t.p, 'POST', 'dismiss', '', H);
    assert.strictEqual(t.until, 0);
    r = await call(t.p, 'POST', 'ring', '', H);
    assert.strictEqual(r.body.how, 'started', 'a ring right after a close starts a new popup');
    t.running = false;
    console.log('ok  a second ring extends the popup; a ring after a close starts a new one');

    t.now += 60000;
    r = await call(t.p, 'POST', 'ring', JSON.stringify({ seconds: 30 }), H);
    assert.strictEqual(t.until, t.now / 1000 + 30, 'seconds from Home Assistant');
    r = await call(t.p, 'POST', 'dismiss', '', H);
    assert.strictEqual(t.until, 0, 'dismiss closes it');
    r = await call(t.p, 'POST', 'dismiss', '', {});
    assert.strictEqual(r.code, 401);
    console.log('ok  seconds override and dismiss');

    await call(t.p, 'POST', 'arm', { armed: false });
    t.running = false; t.now += 60000;
    r = await call(t.p, 'POST', 'ring', '', H);
    assert.deepStrictEqual([r.body.shown, r.body.reason], [false, 'Paused']);
    t.power = 4;
    r = await call(t.p, 'POST', 'test', {});
    assert.strictEqual(r.body.result.shown, true, 'the test button ignores pause and power');
    await call(t.p, 'POST', 'arm', { armed: true });
    console.log('ok  pause, and the test button');

    await call(t.p, 'POST', 'settings', { backCloses: false, screen: '3840x2160', chimeVolume: 0, inches: 24 });
    t.running = false; t.power = 1; t.now += 60000;
    await call(t.p, 'POST', 'ring', '', H);
    assert(t.launched.indexOf("'--no-back'") >= 0 && t.launched.indexOf("'--screen' '3840x2160'") >= 0);
    assert(t.launched.indexOf("'--chime-volume' '0'") >= 0 && t.launched.indexOf("'--inches' '24'") >= 0);
    await call(t.p, 'POST', 'settings', { backCloses: true, screen: '1920x1080', chimeVolume: 70, inches: 8 });
    console.log('ok  settings reach the program');

    r = await call(t.p, 'GET', 'state');
    assert(r.body.tv && r.body.tv.power === 'on' && r.body.program.ok && r.body.layout.picW === 256 && r.body.log.length > 5);
    assert.strictEqual(r.body.log[0].via, 'ha', 'newest first');
    r = await call(t.p, 'GET', 'ui');
    assert(/Doorbell Popup/.test(r.body) && /X-Doorbell-Token/.test(r.body) && /Quick replies/.test(r.body) && /trigger: webhook/.test(r.body));
    await call(t.p, 'POST', 'settings', { reply1: 'Coming!', reply2: 'Please leave it at the door', haUrl: 'http://192.168.1.137:8123' });
    t.running = false; t.now += 60000;
    await call(t.p, 'POST', 'ring', '', H);
    assert(t.launched.indexOf("'--reply' 'Coming!' '--reply' 'Please leave it at the door' '--reply-url' 'http://192.168.1.137:8123/api/webhook/" + hookId + "'") >= 0, 'the menu reaches the program');
    await call(t.p, 'POST', 'reset', {});
    assert.strictEqual(t.config.reply1, 'Coming!', 'Defaults keeps the replies');
    assert.strictEqual((await call(t.p, 'GET', 'nope')).code, 404);
    console.log('ok  state and page');

    // The extra port for Home Assistant when Vetro's pairing is on.
    const port = await new Promise((res) => { const s = http.createServer(); s.listen(0, () => { const p = s.address().port; s.close(() => res(p)); }); });
    r = await call(t.p, 'POST', 'settings', { port });
    await new Promise((res) => setTimeout(res, 100));
    assert.strictEqual((await call(t.p, 'GET', 'state')).body.listener.listening, true);
    t.running = false; t.now += 60000;
    const post = (pathName, headers) => new Promise((res, rej) => {
        const q = http.request({ host: '127.0.0.1', port, path: pathName, method: 'POST', headers }, (resp) => {
            let b = ''; resp.on('data', (c) => { b += c; }); resp.on('end', () => res({ code: resp.statusCode, body: JSON.parse(b) }));
        });
        q.on('error', rej); q.end('{}');
    });
    let pr = await post('/ring', {});
    assert.strictEqual(pr.code, 401);
    pr = await post('/ring', { 'X-Doorbell-Token': token });
    assert.deepStrictEqual([pr.code, pr.body.shown, pr.body.how], [200, true, 'started']);
    pr = await post('/dismiss?token=' + token, {});
    assert.strictEqual(pr.body.closed, true);
    t.p.stop();
    await new Promise((res) => setTimeout(res, 100));
    await assert.rejects(post('/ring', { 'X-Doorbell-Token': token }), 'the port closes with the Shard');
    console.log('ok  extra port: ring and dismiss with the token, closed on stop');

    // A damaged program is not written.
    const d = tv();
    fs.writeFileSync(path.join(d.dir, 'overlay.b64'), fs.readFileSync(path.join(d.dir, 'overlay.b64'), 'utf8').replace(/A/, 'B'));
    d.p.start();
    assert(!fs.existsSync(path.join(d.dir, 'overlay', 'vetro-doorbell.dll')));
    r = await call(d.p, 'GET', 'state');
    assert(/damaged/.test(r.body.program.error));
    await call(d.p, 'POST', 'settings', { url: 'http://x/y' });
    r = await call(d.p, 'POST', 'ring', '', { 'x-doorbell-token': d.config.token });
    assert.strictEqual(r.body.shown, false);
    d.p.stop();
    console.log('ok  a damaged program is refused');

    // No dotnet on the TV.
    const n = tv({ config: { url: 'http://x/y' } });
    n.dotnet = false; n.p.start();
    r = await call(n.p, 'POST', 'ring', '', { 'x-doorbell-token': n.config.token });
    assert.deepStrictEqual([r.body.shown, r.body.reason], [false, 'This TV has no /usr/bin/dotnet']);
    n.p.stop();
    console.log('ok  no dotnet: says so');

    console.log('\nall tests passed');
})().catch((e) => { console.error('FAIL', e); process.exit(1); });
