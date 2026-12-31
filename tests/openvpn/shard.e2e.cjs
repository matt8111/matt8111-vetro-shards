// The whole Shard as Vetro runs it, with a root helper like the TV's (no sbin on its PATH). Run by e2e.py inside the "tv" namespace.
//   node shard.e2e.cjs FILE.ovpn CA.crt
'use strict';
const cp = require('child_process'), fs = require('fs'), path = require('path'), assert = require('assert'), http = require('http');
const W = '/tmp/ovtest', dir = W + '/shard', D = '/opt/vetro-openvpn', R = '/dev/shm/vetro-openvpn.d';
const sleep = (ms) => new Promise((r) => setTimeout(r, ms)), sh = (c) => cp.spawnSync('sh', ['-c', c], { encoding: 'utf8' }).stdout.trim();
const popups = () => (fs.existsSync(W + '/popups') ? fs.readFileSync(W + '/popups', 'utf8').trim().split('\n') : []);
fs.rmSync(D, { recursive: true, force: true }); fs.rmSync(R, { recursive: true, force: true }); fs.rmSync(dir, { recursive: true, force: true }); fs.rmSync(W + '/popups', { force: true });
fs.cpSync(path.join(__dirname, '..', '..', 'plugins', 'openvpn'), dir, { recursive: true });
const commands = []; let longest = 0;
const execute = (cmd, ms) => new Promise((resolve) => {
    commands.push(cmd); const t = Date.now();
    cp.execFile('/bin/sh', ['-c', cmd], { timeout: ms, env: { PATH: W + '/uep:/usr/local/bin:/usr/bin:/bin', DOTNET: W + '/dotnet', VETRO_OVPN_SH: W + '/uep/sh' }, maxBuffer: 1e7 }, (e, stdout, stderr) => { longest = Math.max(longest, Date.now() - t); resolve({ stdout, stderr, exit_code: e ? e.code || 1 : 0 }); });
});
const web = () => sh('curl --noproxy 198.51.100.1 -s --max-time 3 http://198.51.100.1/');
(async () => {
    const shard = require(dir + '/index.js')({ id: 'openvpn', dir, execute, config: { get: () => ({}), set() {} } });
    const server = http.createServer((q, s) => { if (shard.route(q, s, q.url.slice(1)) === false) { s.writeHead(404); s.end(); } });
    await new Promise((r) => server.listen(0, '127.0.0.1', r));
    const call = (sub, body) => new Promise((ok, no) => {
        const q = http.request({ port: server.address().port, host: '127.0.0.1', path: '/' + sub, method: body ? 'POST' : 'GET' }, (s) => { let t = ''; s.on('data', (c) => t += c); s.on('end', () => { try { ok(JSON.parse(t)); } catch (e) { ok(t); } }); });
        q.on('error', no); if (body) q.write(JSON.stringify(body)); q.end();
    });
    const act = (b) => call('action', b), fails = async (b, re) => { const r = await act(b); assert(r.ok === false && re.test(r.error), JSON.stringify(r)); return r.error; };
    const until = async (f, ms, what) => { const end = Date.now() + ms; for (;;) { const s = await call('state'); if (f(s)) return s; if (Date.now() > end) throw new Error(what + ': ' + JSON.stringify(s) + '\n' + sh('cat ' + D + '/log')); await sleep(300); } };

    shard.start();
    assert(/<title>OpenVPN/.test(await call('ui')));
    let s = await until((x) => x.installed && !x.preparing, 20000, 'not installed'); assert(!s.probeError && /^1\.0\./.test(s.probe.version), JSON.stringify(s)); assert.deepStrictEqual(s.profiles, []);
    await fails({ action: 'start' }, /Add a profile first/);
    const file = fs.readFileSync(process.argv[2], 'utf8').replace(/remote \S+ 1198/, 'remote 203.0.113.10 1198').replace(/<ca>[\s\S]*<\/ca>/, '<ca>\n' + fs.readFileSync(process.argv[3], 'utf8') + '</ca>');
    const pw = 'pa ss"w\u00f6rd';
    await fails({ action: 'save', name: 'PIA Italy', conf: file }, /name can have/);
    console.error('  ' + await fails({ action: 'save', name: 'PIA', conf: file }, /user name and password/));
    console.error('  ' + await fails({ action: 'save', name: 'PIA', conf: '[Interface]\nPrivateKey = x\n[Peer]\n' }, /WireGuard/));
    console.error('  ' + await fails({ action: 'save', name: 'PIA', conf: file.replace('dev tun', 'dev tap'), user: 'u', password: 'p' }, /tap/));
    s = await act({ action: 'save', name: 'PIA', conf: file, user: 'p1234567', password: 'wrong' }); assert(s.profiles.length === 1 && s.profile === 'PIA' && s.profiles[0].hasLogin, JSON.stringify(s)); assert.deepStrictEqual(s.profiles[0].warnings, []);
    console.error('  ' + await fails({ action: 'start' }, /refused the user name/)); s = await call('state'); assert(s.state === 'failed' && s.refused === 'login'); assert.deepStrictEqual(popups(), []);
    const vpn = new (require(dir + '/index.js').OpenVpn)(execute, dir); vpn.ready = true; await vpn.supervise(); assert(!(await call('state')).running, 'tried a refused login again');
    s = await act({ action: 'save', name: 'PIA', user: 'p1234567', password: pw }); assert(!s.refused);
    sh('ip tuntap add dev nordtun mode tun'); await fails({ action: 'start' }, /other VPN Shard/); sh('ip link del nordtun');
    s = await act({ action: 'start' }); assert(s.state === 'up' && s.active === 'PIA' && s.killswitch, JSON.stringify(s)); assert(web().startsWith('10.8.0.')); assert((await call('ip')).ip === null);
    const ask = () => sh('python3 ' + W + '/dns.py 192.168.50.1'); assert(s.homedns && ask() === '1.1.1.1', 'home DNS is not the default');
    s = await act({ action: 'configure', settings: { homedns: false } }); assert(s.state === 'up' && ask() === '2.2.2.2', ask()); s = await act({ action: 'configure', settings: { homedns: true } });
    await fails({ action: 'remove', name: 'PIA' }, /in use/);
    s = await act({ action: 'configure', settings: { killswitch: false } }); assert(s.state === 'up' && !s.killswitch); s = await act({ action: 'configure', settings: { killswitch: true } }); assert(s.state === 'up' && s.killswitch);

    // The program dies: the TV stays blocked, is told, and is connected again at the next check, and hears that too.
    sh('pkill -9 -f "[v]etro-ovpn.dll up"'); await sleep(1500); assert.strictEqual(web(), '', 'leaked after a crash'); assert.strictEqual(popups().length, 1); assert(/^off VPN disconnected/.test(popups()[0]));
    await vpn.supervise(); s = await until((x) => x.state === 'up', 15000, 'not restarted'); await sleep(600); assert(web().startsWith('10.8.0.')); assert(/^ok VPN connected again .*It was off for/.test(popups()[1]), popups().join('|')); assert((await call('state')).popup, 'an unread message went away'); s = await act({ action: 'hush' }); assert(!s.popup);
    // Everything dies, also run.sh, and nothing is to start it again: the rules go.
    await act({ action: 'configure', settings: { autostart: false } }); sh('pkill -9 -f "[r]un.sh PIA"; pkill -9 -f "[v]etro-ovpn.dll up"'); assert.strictEqual(web(), ''); await vpn.supervise(); assert.strictEqual(web(), '203.0.113.1');
    await act({ action: 'configure', settings: { autostart: true } }); await act({ action: 'start' });

    // Switched off and on, as when Vetro restarts.
    await shard.stop(); assert(!sh('ip link').includes('ovpntun') && web() === '203.0.113.1'); assert((await call('state')).enabled);
    shard.start(); shard.onAgent(true); await until((x) => x.state === 'up', 20000, 'not back');
    s = await act({ action: 'popup' }); assert(s.ok); await sleep(300); assert(/^off VPN disconnected This is only a test/.test(popups().pop())); assert((await call('state')).popup);
    s = await act({ action: 'stop' }); assert(s.state === 'off' && !s.enabled && !s.popup, JSON.stringify(s)); await vpn.supervise(); assert(!(await call('state')).running); assert.strictEqual(web(), '203.0.113.1');
    assert(/connected: 203/.test((await call('log')).log));

    // Turned off while it is still connecting.
    sh('sed -i s/203.0.113.10/203.0.113.77/ ' + D + '/profiles/PIA.ovpn'); const slow = act({ action: 'start' }); await sleep(2500); const t0 = Date.now(); s = await act({ action: 'stop' }); assert(s.state === 'off' && Date.now() - t0 < 6000, JSON.stringify(s)); assert(/Stopped/.test((await slow).error));
    sh('sed -i s/203.0.113.77/203.0.113.10/ ' + D + '/profiles/PIA.ovpn'); await act({ action: 'start' }); await act({ action: 'stop' });

    // Nothing secret in a command, a log or a readable file.
    const seen = commands.map((c) => { const m = /^echo (\S+) \| base64 -d/.exec(c); return c + Buffer.from(m[1], 'base64').toString(); }).join('\n'), log = fs.readFileSync(D + '/log', 'utf8');
    for (const x of [pw, 'BEGIN CERTIFICATE', 'p1234567']) assert(!seen.includes(x) && !log.includes(x) && !JSON.stringify(await call('state')).includes(x), 'exposed: ' + x);
    assert.strictEqual(sh('find ' + D + ' ' + R + ' -perm /077'), ''); assert.deepStrictEqual(fs.readdirSync(dir).filter((n) => /^handoff/.test(n)), []);
    s = await act({ action: 'reset' }); assert(s.profiles.length === 0 && s.profile === ''); assert.strictEqual(sh('ls ' + D + '/profiles'), '');
    shard.stop(); server.close(); console.log('longest command ' + (longest / 1000).toFixed(1) + ' s'); process.exit(0);
})().catch((e) => { console.error(e.stack || e); process.exit(1); });
