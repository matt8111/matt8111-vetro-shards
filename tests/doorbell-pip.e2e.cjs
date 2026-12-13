// End to end on a Linux desktop, for development: the real Shard runs its real shell scripts, which start the real popup
// program (EFL's in-memory "buffer" engine stands in for the TV's screen) against overlay/tests/fake_camera.py.
//
//   python3 overlay/tests/fake_camera.py 18085 FRAMES_DIR &      (a folder of .jpg files)
//   ln -s "$(command -v dotnet)" /usr/bin/dotnet                 (the scripts call /usr/bin/dotnet, as on the TV)
//   node tests/doorbell-pip.e2e.cjs 18085
//
// Needs libelementary (EFL 1.25 or later) and root, like the TV. Writes /tmp/vetro-doorbell and /tmp/doorbell-e2e.pam.
'use strict';
const assert = require('assert'), path = require('path'), fs = require('fs'), os = require('os'), cp = require('child_process');
const { EventEmitter } = require('events');
const src = path.join(__dirname, '..', 'plugins', 'doorbell-pip');
const port = +process.argv[2] || 18085;
const RUN = '/tmp/vetro-doorbell';

// A stand-in "aplay" first on PATH: it notes each ding-dong (a desktop has no Tizen audio-io).
const bin = fs.mkdtempSync(path.join(os.tmpdir(), 'doorbell-e2e-bin-'));
fs.writeFileSync(path.join(bin, 'aplay'), '#!/bin/sh\nfor a; do f=$a; done\ncmp -s "$f" /tmp/vetro-doorbell/chime.wav && echo played >> ' + bin + '/count\n', { mode: 0o755 });
const dings = () => { try { return fs.readFileSync(path.join(bin, 'count'), 'utf8').split('\n').filter(Boolean).length; } catch (e) { return 0; } };
Object.assign(process.env, { VETRO_DOORBELL_DESKTOP: '1', ELM_DISPLAY: 'buffer', ELM_ENGINE: 'buffer', PATH: bin + ':' + process.env.PATH,
    VETRO_DOORBELL_SNAPSHOT: '/tmp/doorbell-e2e.pam', VETRO_DOORBELL_SNAPSHOT_AT: '2.5' });

const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'doorbell-e2e-'));
for (const f of fs.readdirSync(src)) fs.copyFileSync(path.join(src, f), path.join(dir, f));
let config = {};
const ctx = {
    id: 'doorbell-pip', dir,
    config: { get: () => JSON.parse(JSON.stringify(config)), set: (c) => { config = JSON.parse(JSON.stringify(c)); return true; } },
    execute: (cmd, timeout) => new Promise((resolve) => {
        cp.exec(cmd, { shell: '/bin/sh', timeout: timeout || 15000 }, (err, stdout, stderr) => resolve({ exit_code: err ? err.code || 1 : 0, stdout, stderr }));
    })
};
const p = require(path.join(src, 'index.js'))(ctx);

function call(method, sub, body, headers) {
    return new Promise((resolve) => {
        const r = new EventEmitter(); r.method = method; r.url = '/plugins/doorbell-pip/api/' + sub; r.headers = headers || {};
        setImmediate(() => { if (body !== undefined) r.emit('data', Buffer.from(JSON.stringify(body))); r.emit('end'); });
        const res = { code: 0, writeHead(c) { this.code = c; }, end(b) { resolve({ code: this.code, body: JSON.parse(b) }); } };
        p.route(r, res, sub);
    });
}
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const olog = () => { try { return fs.readFileSync(RUN + '/overlay.log', 'utf8'); } catch (e) { return ''; } };
const running = () => { try { const pid = +fs.readFileSync(RUN + '/overlay.pid', 'utf8'); process.kill(pid, 0); return pid; } catch (e) { return 0; } };

(async () => {
    try { fs.unlinkSync(RUN + '/overlay.log'); } catch (e) { /* none */ }
    try { fs.unlinkSync('/tmp/doorbell-e2e.pam'); } catch (e) { /* none */ }
    p.start();
    const H = { 'x-doorbell-token': config.token };
    await call('POST', 'settings', { url: 'http://127.0.0.1:' + port + '/live', title: 'Front door' });

    let r = await call('POST', 'ring', {}, H);
    console.log('ring 1:', JSON.stringify(r.body));
    assert(r.body.shown && /^started/.test(r.body.how));
    await sleep(3500);
    const pid = running();
    assert(pid, 'the popup program is running');
    assert(/first picture after/.test(olog()), 'it shows the camera');
    assert(fs.existsSync('/tmp/doorbell-e2e.pam'), 'snapshot of the window');
    console.log('ok  started by the Shard, first picture shown (pid ' + pid + ')');
    assert(/ding-dong played \(aplay\)/.test(olog()) && dings() === 1, 'one ding-dong');
    console.log('ok  ding-dong played when the popup appeared (through the stand-in aplay)');

    const before = +fs.readFileSync(RUN + '/until', 'utf8');
    await sleep(1100);
    r = await call('POST', 'ring', {}, H);
    assert.strictEqual(r.body.how, 'extended');
    assert(+fs.readFileSync(RUN + '/until', 'utf8') > before, 'closing time moved');
    assert.strictEqual(running(), pid, 'same window, no second one');
    await sleep(900);
    assert(/rang again/.test(olog()) && dings() === 2, 'a second ding-dong for the second ring');
    console.log('ok  second ring extends the same window, with a second ding-dong');

    r = await call('GET', 'state');
    assert(r.body.tv && r.body.tv.running === true && r.body.tv.overlayLog.length > 3, JSON.stringify(r.body.tv || r.body).slice(0, 400));
    console.log('ok  state sees it: ' + r.body.tv.overlayLog.slice(-1)[0]);

    r = await call('POST', 'dismiss', {}, H);
    await sleep(1200);
    assert(!running(), 'closed');
    assert(/closed by the Shard/.test(olog()) && /\bclosed\n/.test(olog()));
    console.log('ok  dismissed from Home Assistant: the window faded out and the program ended');

    r = await call('POST', 'settings', { seconds: 5 });
    r = await call('POST', 'ring', {}, H);
    assert(/^started/.test(r.body.how), 'started again after the close: ' + r.body.how);
    await sleep(6500);
    assert(!running() && /time is up/.test(olog()));
    console.log('ok  closes on its own when the time is up');
    p.stop();
    console.log('\nend-to-end passed\n--- popup log ---\n' + olog());
})().catch((e) => { console.error('FAIL', e, '\n--- popup log ---\n' + olog()); process.exit(1); });
