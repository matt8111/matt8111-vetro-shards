'use strict';
// OpenVPN on the TV: profiles are ordinary .ovpn files from a provider (Private Internet Access and others) or from a
// server of your own. The VPN program is a small OpenVPN client written for this Shard in C# (source in core/, in the
// repository), run with the TV's own /usr/bin/dotnet like Vetro's launcher. It is managed code, so firmware that refuses
// unsigned native programs has nothing to refuse, and it is small enough to ship in this bundle: nothing is downloaded.
//
//  program.b64   the program (base64, a bundle holds text only); program.sha256 is checked before it is installed
//  net.sh        routes, DNS and firewall: everything that changes the TV, all of it in memory
//  run.sh        runs the program for one profile and clears up when it ends by itself
//  popup.sh      the message on the TV when the VPN drops (it stays until OK is pressed) or comes back
//
// They are installed in /opt/vetro-openvpn, which only root can open, with the profiles and logins. A profile's text and
// login never go on a command line, where any process could read them: they are handed over in a file that only this
// Shard's user and root can read, and never read back. Plain ES5: older TVs run Node 4.4.
var fs = require('fs'), path = require('path'), crypto = require('crypto');

var DIR = '/opt/vetro-openvpn', RUN = '/dev/shm/vetro-openvpn.d', DLL = DIR + '/vetro-ovpn.dll';
var SCRIPTS = ['net.sh', 'run.sh', 'popup.sh', 'vetro-ovpn.runtimeconfig.json'];
var NAME = /^[A-Za-z0-9][A-Za-z0-9_-]{0,31}$/, HANDOFF = /^handoff-[0-9a-f]{32}$/;
var MAX_CONF = 200 * 1024, MAX_BODY = 512 * 1024, MAX_PROFILES = 20;
var TICK_MS = 60000, FIRST_TICK_MS = 12000, AGENT_TICK_MS = 1000, RETRY_MS = 120000, START_MS = 55000, POLL_MS = 1200;

// Node 4.4 has a Buffer.from inherited from Uint8Array that does not take a string; Node 5.10+ has the real one.
function bytes(s) { return Buffer.from && Buffer.from !== Uint8Array.from ? Buffer.from(s) : new Buffer(s); }
function sha256(b) { return crypto.createHash('sha256').update(b).digest('hex'); }
function wrap(s) { return 'echo ' + bytes(s).toString('base64') + ' | base64 -d | sh'; }
function later(ms) { return new Promise(function (ok) { setTimeout(ok, ms); }); }
function parse(t) { try { return JSON.parse(t); } catch (e) { return null; } }
function lines(r) { return String(r && r.stdout || '').split('\n'); }
function failure(r, fallback) {
    var t = String(r && (r.stderr || r.stdout) || '').trim().split('\n').slice(-2).join(' · ');
    return new Error(t ? fallback + ': ' + t : fallback);
}

// Some TVs' root helper has no sbin on its PATH, where ip and iptables are.
var HEAD = 'PATH=/usr/local/sbin:/usr/sbin:/sbin:${PATH:-/usr/local/bin:/usr/bin:/bin}; export PATH\numask 077\ncd /\n' +
    'D=' + DIR + '; R=' + RUN + '\n' +
    // /dev/shm is writable by everyone: only a real folder of root's is used, anything else there is replaced.
    'if [ -L $R ] || [ ! -d $R ] || [ "$(stat -c %u $R)" != 0 ]; then rm -rf "${R:?}"; mkdir -m 700 $R || { echo "E|No room in memory for the VPN"; exit 1; }; fi\n' +
    'dn() { HOME=/tmp DOTNET_EnableDiagnostics=0 COMPlus_EnableDiagnostics=0 /usr/bin/dotnet ' + DLL + ' "$@"; }\n' +
    'cfg() { touch $D/config; grep -v "^$1=" $D/config > $D/config.new; echo "$1=$2" >> $D/config.new; mv -f $D/config.new $D/config; }\n' +
    // is FILE TEXT: the process id in FILE, when that process is still the one TEXT is part of
    'is() { p=$(cat $R/$1 2>/dev/null); case "$p" in ""|*[!0-9]*) return 1;; esac; case "$(tr "\\000" " " < /proc/$p/cmdline 2>/dev/null)" in *"$2"*) echo $p;; *) return 1;; esac; }\n' +
    'pid() { is pid "VETRO_OVPN_RUN"; }\n' +
    'hush() { sh -s hush < $D/popup.sh; }\n' +
    'halt() {\n  : > $R/stop; n=0; while pid >/dev/null && [ $n -lt 40 ]; do sleep 0.2 2>/dev/null || sleep 1; n=$((n+1)); done\n' +
    '  x=$(pid) && kill -9 $x 2>/dev/null; x=$(is program-pid "vetro-ovpn.dll up ") && kill -9 $x 2>/dev/null\n' +
    '  sh -s down < $D/net.sh; for f in pid program-pid status stop was-up told refused; do rm -f "${R:?}/$f"; done\n}\n';

var STATE = '[ -s $D/vetro-ovpn.dll ] && echo "INSTALLED|$(cat $D/.source 2>/dev/null)"\n' +
    '[ -f $D/config ] && sed "s/^/CFG|/" $D/config\n' +
    'pid >/dev/null && echo "RUN|1"\n' +
    '[ -s $R/status ] && echo "ST|$(cat $R/status)"\n' +
    '[ -s $R/refused ] && echo "REFUSED|$(cat $R/refused)"\n' +
    '[ -s $R/probe ] && echo "PROBE|$(cat $R/probe)"\n' +
    'is stays "vetro-ovpn.dll toast " >/dev/null && echo "POPUP|1"\n' +
    'ip link show nordtun >/dev/null 2>&1 && echo "OTHER|1"\n' +
    'for f in $D/profiles/*.json; do [ -f "$f" ] || continue; n=${f##*/}; n=${n%.json}; a=0; [ -s "$D/profiles/$n.auth" ] && a=1; echo "P|$n|$a|$(cat "$f")"; done\n' +
    // rules without a program: a crash
    'pid >/dev/null || { ip rule | grep -q "^3090[0-2]:" && echo "LEFT|1"; }\ntrue\n';

function parseState(out) {
    var s = { installed: false, source: null, running: false, state: 'off', profile: '', killswitch: true, autostart: true, popups: true, homedns: true, enabled: false, profiles: [], other: false, popup: false, leftovers: false, refused: null, error: '', probe: null };
    out.forEach(function (l) {
        var i = l.indexOf('|'), k = l.slice(0, i), v = l.slice(i + 1), m, st;
        if (k === 'INSTALLED') { s.installed = true; s.source = v.trim(); }
        else if (k === 'RUN') s.running = true;
        else if (k === 'OTHER') s.other = true;
        else if (k === 'POPUP') s.popup = true;
        else if (k === 'LEFT') s.leftovers = true;
        else if (k === 'REFUSED') s.refused = v.trim();
        else if (k === 'PROBE') s.probe = parse(v);
        else if (k === 'CFG' && (m = /^([A-Z]+)=(.*)$/.exec(v))) {
            if (m[1] === 'PROFILE') s.profile = NAME.test(m[2]) ? m[2] : '';
            else if (m[1] === 'KILLSWITCH') s.killswitch = m[2] !== '0';
            else if (m[1] === 'AUTOSTART') s.autostart = m[2] !== '0';
            else if (m[1] === 'POPUPS') s.popups = m[2] !== '0';
            else if (m[1] === 'HOMEDNS') s.homedns = m[2] !== '0';
            else if (m[1] === 'ENABLED') s.enabled = m[2] === '1';
        } else if (k === 'P') {
            m = /^([A-Za-z0-9_-]+)\|([01])\|(.*)$/.exec(v); st = m && parse(m[3]);
            if (st) { st.name = m[1]; st.hasLogin = m[2] === '1'; st.ready = !st.needsLogin || st.hasLogin; s.profiles.push(st); }
        } else if (k === 'ST' && (st = parse(v))) s.live = st;
    });
    var L = s.live || {}; delete s.live;
    s.error = L.error || '';
    if (s.running) {
        s.state = L.state === 'up' || L.state === 'reconnecting' ? L.state : 'connecting';
        s.server = L.server || ''; s.address = L.address || ''; s.cipher = L.cipher || ''; s.since = L.since || 0; s.rx = L.rx || 0; s.tx = L.tx || 0; s.active = L.profile || '';
    } else if (L.state === 'failed') s.state = 'failed';
    return s;
}

function OpenVpn(execute, dir) {
    this.execute = execute; this.dir = dir || ''; this.busy = false; this.last = null; this.files = null; this.ready = false;
    this.autoFailedAt = 0; this.installError = null; this.cancel = false;
}
function lock(self, work) {
    if (self.busy) return Promise.reject(new Error('Another change is under way: try again in a moment'));
    self.busy = true;
    return Promise.resolve().then(work).then(function (v) { self.busy = false; return v; }, function (e) { self.busy = false; throw e; });
}
OpenVpn.prototype.run = function (script, ms) {
    return this.execute(wrap(HEAD + script), ms || 15000).then(function (r) {
        var e = lines(r).filter(function (l) { return l.indexOf('E|') === 0; })[0];
        if (e) throw new Error(e.slice(2));
        return r;
    });
};

OpenVpn.prototype.own = function (name) {
    var places = [path.join(__dirname, name), path.join(this.dir, name)];
    for (var i = 0; i < places.length; i++) { try { return fs.readFileSync(places[i]); } catch (e) { /* next */ } }
    throw new Error(name + ' is missing: install this Shard again');
};
// What is installed is this version's when .source holds the hash of all the files.
OpenVpn.prototype.source = function () {
    if (!this.files) {
        var self = this, f = { program: this.own('program.b64').toString('utf8').replace(/\s+/g, ''), sha: this.own('program.sha256').toString('utf8').trim(), scripts: {} };
        SCRIPTS.forEach(function (n) { f.scripts[n] = self.own(n).toString('utf8'); });
        f.id = sha256(bytes(f.sha + SCRIPTS.map(function (n) { return f.scripts[n]; }).join('\0')));
        this.files = f;
    }
    return this.files;
};
OpenVpn.prototype.install = function () {
    var self = this;
    return lock(this, function () {
        var f = self.source();
        return self.run('[ "$(cat $D/.source 2>/dev/null)" = ' + f.id + ' ] && [ -s $R/probe ] && { echo "OK|"; exit 0; }\ntrue\n').then(function (r) {
            if (/^OK\|/m.test(r.stdout || '')) return null;
            return handoff(self, f.program, function (file) {
                var s = '[ -x /usr/bin/dotnet ] || { echo "E|This TV has no .NET (/usr/bin/dotnet), which the VPN program needs"; exit 0; }\n' +
                    'mkdir -p $D/profiles && chmod 700 $D $D/profiles || { echo "E|$D cannot be made"; exit 0; }\n' +
                    'was=0; pid >/dev/null && was=1\n' +
                    'base64 -d < ' + file + ' > ' + DLL + '.new; rm -f ' + file + '\n' +
                    '[ "$(sha256sum < ' + DLL + '.new | cut -d" " -f1)" = ' + f.sha + ' ] || { rm -f ' + DLL + '.new; echo "E|The VPN program arrived damaged: install this Shard again"; exit 0; }\n' +
                    '[ $was = 1 ] && halt\nmv -f ' + DLL + '.new ' + DLL + '\n';
                SCRIPTS.forEach(function (n) { s += 'echo ' + bytes(f.scripts[n]).toString('base64') + ' | base64 -d > $D/' + n + '.new && mv -f $D/' + n + '.new $D/' + n + '\n'; });
                return self.run(s + 'dn probe > $R/probe 2>&1; [ -s $R/probe ] || echo \'{"error":"The TV did not run the VPN program"}\' > $R/probe\necho ' + f.id + ' > $D/.source; echo "OK|"\n', 60000);
            }).then(function (r2) { if (!/^OK\|/m.test(r2.stdout || '')) throw failure(r2, 'The VPN program could not be installed'); });
        }).then(function () { self.ready = true; self.installError = null; }, function (e) { self.installError = e.message; throw e; });
    });
};

OpenVpn.prototype.read = function () {
    var self = this;
    return this.run(STATE).then(function (r) {
        var s = parseState(lines(r));
        s.installError = self.installError; s.preparing = !self.ready && !self.installError; s.busy = self.busy;
        if (s.probe && s.probe.error) s.probeError = s.probe.error;
        return (self.last = s);
    });
};

function chosen(s, name) {
    var p = s.profiles.filter(function (x) { return x.name === name; })[0];
    if (!p) throw new Error(name ? 'There is no profile ' + name : 'Add a profile first');
    if (!p.ready) throw new Error('Profile ' + name + ' needs your VPN user name and password: add them below');
    return p;
}

// Starts the saved profile and waits for the result in short looks, so that Vetro's own commands are not held up.
OpenVpn.prototype.start = function (auto) {
    var self = this;
    return lock(this, function () {
        return self.read().then(function (s) {
            if (!self.ready) throw new Error(self.installError || 'The VPN program is still being prepared: try again in a moment');
            if (s.other) throw new Error('The other VPN Shard is on. Turn it off first: only one VPN can run at a time.');
            chosen(s, s.profile);
            // "told" and "was-up" outlive an automatic restart: the TV was told once, and hears when the VPN is back.
            var keep = auto ? 'for f in told was-up; do [ -e $R/$f ] && mv -f $R/$f $R/keep-$f; done\n' : 'hush\n';
            return self.run(keep + 'halt\nfor f in told was-up; do [ -e $R/keep-$f ] && mv -f $R/keep-$f $R/$f; done\ncfg ENABLED 1\n' +
                'setsid sh -s VETRO_OVPN_RUN ' + s.profile + ' ' + (s.killswitch ? 1 : 0) + ' ' + (s.popups ? 1 : 0) + ' ' + (auto ? 1 : 0) + ' ' + (s.homedns ? 1 : 0) + ' < $D/run.sh > $D/log 2>&1 &\nsleep 1\necho "OK|"\n', 30000);
        }).then(function () {
            var until = Date.now() + START_MS;
            function look() {
                return self.read().then(function (s) {
                    if (s.state === 'up') return s;
                    if (self.cancel) throw new Error('Stopped');
                    if (!s.running) throw new Error((s.error || 'The VPN did not start: see the log') + (s.probeError ? ' (self-test: ' + s.probeError + ')' : ''));
                    if (Date.now() > until) throw new Error('Still not connected' + (s.error ? ': ' + s.error : ''));
                    return later(POLL_MS).then(look);
                });
            }
            return look();
        });
    });
};
// Also in the middle of a start: that one notices within a second or two and lets go.
OpenVpn.prototype.stop = function () {
    var self = this, tries = 0;
    this.cancel = true;
    function free() { return self.busy && ++tries < 40 ? later(250).then(free) : null; }
    return Promise.resolve(free()).then(function () {
        return lock(self, function () { return self.run('hush\nhalt\ncfg ENABLED 0\n', 30000).then(function () { return self.read(); }); });
    }).then(function (s) { self.cancel = false; return s; }, function (e) { self.cancel = false; throw e; });
};

var SWITCHES = { killswitch: 'KILLSWITCH', autostart: 'AUTOSTART', popups: 'POPUPS', homedns: 'HOMEDNS' };
OpenVpn.prototype.configure = function (o) {
    var self = this, script = ''; o = o || {};
    Object.keys(SWITCHES).forEach(function (k) { if (typeof o[k] === 'boolean') script += 'cfg ' + SWITCHES[k] + ' ' + (o[k] ? 1 : 0) + '\n'; });
    if (o.profile !== undefined) { if (!NAME.test(String(o.profile))) return Promise.reject(new Error('Bad profile name')); script += 'cfg PROFILE ' + o.profile + '\n'; }
    if (!script) return this.read();
    return this.read().then(function (before) {
        if (o.profile !== undefined && before.running) chosen(before, o.profile);
        return lock(self, function () { return self.run(script); }).then(function () {
            var restart = before.running && ['profile', 'killswitch', 'popups', 'homedns'].some(function (k) { return o[k] !== undefined && o[k] !== before[k]; });
            return restart ? self.start() : self.read();
        });
    });
};

// Hands text to a root command in a file: new, readable only by this user and root, and gone when the command has read it.
function handoff(self, text, use) {
    var file = path.join(self.dir, 'handoff-' + crypto.randomBytes(16).toString('hex'));
    if (!self.dir || !/^\/[A-Za-z0-9_.\/-]+$/.test(file)) return Promise.reject(new Error('Unexpected Shard folder ' + self.dir));
    function gone() { try { fs.unlinkSync(file); } catch (e) { /* the command removed it */ } }
    try { var fd = fs.openSync(file, 'wx', 384), b = bytes(text); try { for (var at = 0; at < b.length;) at += fs.writeSync(fd, b, at, b.length - at, null); } finally { fs.closeSync(fd); } }
    catch (e) { gone(); return Promise.reject(new Error('The TV could not store the data: ' + e.message)); }
    return Promise.resolve().then(function () { return use(file); }).then(function (r) { gone(); return r; }, function (e) { gone(); throw e; });
}
function clearHandoffs(dir) {
    var names = []; try { names = fs.readdirSync(dir || ''); } catch (e) { return; }
    names.forEach(function (n) { if (HANDOFF.test(n)) { try { fs.unlinkSync(path.join(dir, n)); } catch (e) { /* gone */ } } });
}

// A new profile, a new file for an old one, or only a new login (no file). The program checks the file first.
OpenVpn.prototype.save = function (o) {
    var self = this, name = o.name, conf = o.conf, user = o.user, password = o.password;
    if (typeof name !== 'string' || !NAME.test(name)) return Promise.reject(new Error('The name can have letters, digits, - and _, up to 32'));
    if (conf !== undefined && typeof conf !== 'string' || user !== undefined && typeof user !== 'string' || password !== undefined && typeof password !== 'string') return Promise.reject(new Error('Bad request'));
    conf = conf || ''; user = (user || '').trim(); password = password || '';
    if (bytes(conf).length > MAX_CONF) return Promise.reject(new Error('The file is too large for an .ovpn file'));
    if (/[\r\n\0]/.test(user + password) || user.length > 256 || password.length > 256) return Promise.reject(new Error('The user name or password has characters that cannot be used'));
    if (!!user !== !!password) return Promise.reject(new Error('Fill in both the user name and the password'));
    if (!self.ready) return Promise.reject(new Error(self.installError || 'The VPN program is still being prepared: try again in a moment'));
    return this.read().then(function (s) {
        var old = s.profiles.filter(function (p) { return p.name === name; })[0];
        if (!conf.trim() && !old) throw new Error('Load an .ovpn file or paste its text');
        if (!conf.trim() && !user) throw new Error('Load a file, or fill in the login to change');
        if (!old && s.profiles.length >= MAX_PROFILES) throw new Error('There are already ' + MAX_PROFILES + ' profiles');
        return lock(self, function () {
            var step = Promise.resolve(old);
            if (conf.trim()) step = handoff(self, conf, function (f) {
                return self.run('cat ' + f + ' > $D/new.ovpn; rm -f ' + f + '\ndn check < $D/new.ovpn > $D/new.json; echo "CHECK|$(cat $D/new.json)"\n', 30000);
            }).then(function (r) {
                var m = /^CHECK\|(.*)$/m.exec(r.stdout || ''), c = m && parse(m[1]);
                if (!c) throw failure(r, 'The file could not be checked');
                if (c.error) throw new Error(c.error);
                return c;
            });
            return step.then(function (c) {
                if (c.needsLogin && !user && !(old && old.hasLogin)) throw new Error('This file needs your VPN user name and password: fill them in too');
                var place = (conf.trim() ? 'mv -f $D/new.ovpn $D/profiles/' + name + '.ovpn && mv -f $D/new.json $D/profiles/' + name + '.json || { echo "E|The profile could not be stored"; exit 0; }\n' : '') +
                    'rm -f "${R:?}/refused"\n' + (s.profile && s.profiles.some(function (p) { return p.name === s.profile; }) ? '' : 'cfg PROFILE ' + name + '\n');
                if (!user) return self.run(place);
                return handoff(self, user + '\n' + password + '\n', function (f) { return self.run('cat ' + f + ' > $D/login.new; rm -f ' + f + '\n' + place + 'mv -f $D/login.new $D/profiles/' + name + '.auth\n'); });
            }).then(function () { return self.read(); }, function (e) { return self.run('for f in new.ovpn new.json login.new; do rm -f "${D:?}/$f"; done\n').then(function () { throw e; }, function () { throw e; }); });
        });
    });
};
OpenVpn.prototype.remove = function (name) {
    var self = this;
    if (typeof name !== 'string' || !NAME.test(name)) return Promise.reject(new Error('Bad profile name'));
    return this.read().then(function (s) {
        if (s.running && s.profile === name) throw new Error('This profile is in use: turn the VPN off first');
        return lock(self, function () { return self.run('for x in ovpn auth json; do rm -f "${D:?}/profiles/' + name + '.$x"; done\n' + (s.profile === name ? 'cfg PROFILE ""\n' : '')).then(function () { return self.read(); }); });
    });
};
OpenVpn.prototype.reset = function () {
    var self = this;
    return lock(this, function () { return self.run('hush\nhalt\nfor f in profiles config log; do rm -rf "${D:?}/$f"; done; mkdir -m 700 $D/profiles\n', 30000).then(function () { return self.read(); }); });
};
OpenVpn.prototype.log = function () { return this.run('tail -n 40 $D/log 2>/dev/null\n').then(function (r) { return { log: String(r.stdout || '').trim() }; }); };
OpenVpn.prototype.hush = function () { var self = this; return this.run('hush\n').then(function () { return self.read(); }); };
OpenVpn.prototype.testPopup = function () {
    return this.run('sh -s test "VPN disconnected" "This is only a test of the message." < $D/popup.sh; echo "RC|$?"\n').then(function (r) {
        if (/^RC\|10/m.test(r.stdout || '')) throw new Error('The TV\'s picture is off');
        if (!/^RC\|0/m.test(r.stdout || '')) throw failure(r, 'The popup could not be shown');
        return { ok: true };
    });
};
// The address the internet sees. Cloudflare's own address, so that it works without DNS.
OpenVpn.prototype.publicIp = function () {
    return this.run('curl -s --max-time 6 https://1.1.1.1/cdn-cgi/trace\n').then(function (r) {
        var ip = /^ip=([0-9a-fA-F.:]+)$/m.exec(r.stdout || ''), loc = /^loc=([A-Z0-9]{2})$/m.exec(r.stdout || '');
        return { ip: ip ? ip[1] : null, country: loc ? loc[1] : null };
    });
};

// Every minute: starts the VPN again when it was left on with "Keep connected" (after a restart of the TV, or a crash),
// and otherwise clears what a crash left, so that the kill switch cannot keep the TV offline.
OpenVpn.prototype.supervise = function () {
    var self = this;
    if (this.busy) return Promise.resolve(null);
    return this.read().then(function (s) {
        if (s.running) return null;
        var can = s.enabled && s.autostart && !s.refused && !s.other && s.profiles.some(function (p) { return p.name === s.profile && p.ready; });
        if (!can) return s.leftovers ? self.run('sh -s down < $D/net.sh\n') : null;
        if (Date.now() - self.autoFailedAt < RETRY_MS) return null;
        return self.start(true).then(function () { self.autoFailedAt = 0; }, function (e) { self.autoFailedAt = Date.now(); throw e; });
    });
};

function json(res, body, code) { res.writeHead(code || 200, { 'content-type': 'application/json', 'cache-control': 'no-store' }); res.end(JSON.stringify(body)); }
function readJson(req, cb) {
    var chunks = [], size = 0, done = false;
    req.on('data', function (c) { size += c.length; if (size > MAX_BODY) { if (!done) { done = true; cb(new Error('The file is too large')); } return; } chunks.push(c); });
    req.on('end', function () { if (done) return; done = true; var p = parse(Buffer.concat(chunks).toString('utf8') || '{}'); if (!p || typeof p !== 'object' || Array.isArray(p)) return cb(new Error('Bad request')); cb(null, p); });
    req.on('error', function (e) { if (!done) { done = true; cb(e); } });
}

module.exports = function (ctx) {
    var vpn = new OpenVpn(ctx.execute, ctx.dir), page = '', timer = null, first = null, soon = null, stopped = true, ticking = false;
    function noop() { /* kept in installError or the state; the root helper may not be up yet */ }
    function tick() {
        if (stopped || ticking) return;
        ticking = true;
        (vpn.ready ? Promise.resolve() : vpn.install()).then(function () { if (!stopped) return vpn.supervise(); }).catch(noop).then(function () { ticking = false; });
    }
    function reply(res, p) { p.then(function (d) { json(res, d); }, function (e) { json(res, { ok: false, error: String(e && e.message || e) }, 409); }); }
    return {
        start: function () {
            stopped = false;
            try { page = vpn.own('ui.html').toString('utf8'); } catch (e) { page = '<!doctype html><meta charset="utf-8"><p>Page file missing: install this Shard again.</p>'; }
            clearHandoffs(ctx.dir);
            first = setTimeout(tick, FIRST_TICK_MS);
            timer = setInterval(tick, TICK_MS); if (timer.unref) timer.unref();
            if (first.unref) first.unref();
        },
        // Switching the Shard off takes the VPN down and removes every rule, but keeps "VPN on" for when it is switched on again.
        stop: function () {
            stopped = true; clearTimeout(first); clearTimeout(soon); clearInterval(timer);
            try { return vpn.run('[ -s $D/net.sh ] && { hush; halt; }\ntrue\n', 30000).then(noop, noop); } catch (e) { return null; }
        },
        // Vetro 0.7.1 and later say when the root helper has come: after a restart of the TV that is well after this starts.
        onAgent: function (on) { if (!on || stopped) return; vpn.autoFailedAt = 0; clearTimeout(soon); soon = setTimeout(tick, AGENT_TICK_MS); },
        status: function () { var s = vpn.last || {}; return { state: s.state || null, running: !!s.running, profile: s.profile || null, server: s.server || null, error: s.error || vpn.installError || null }; },
        route: function (req, res, sub) {
            if (req.method === 'GET') {
                if (sub === 'ui') { res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store' }); res.end(page); return true; }
                if (sub === 'state') { if (!vpn.ready && !vpn.busy) tick(); reply(res, vpn.read()); return true; }
                if (sub === 'log') { reply(res, vpn.log()); return true; }
                if (sub === 'ip') { reply(res, vpn.publicIp()); return true; }
            }
            if (sub === 'action' && req.method === 'POST') {
                readJson(req, function (err, p) {
                    if (err) return json(res, { ok: false, error: err.message }, 400);
                    reply(res, p.action === 'start' ? vpn.start() : p.action === 'stop' ? vpn.stop() : p.action === 'configure' ? vpn.configure(p.settings)
                        : p.action === 'save' ? vpn.save(p) : p.action === 'remove' ? vpn.remove(p.name) : p.action === 'reset' ? vpn.reset()
                        : p.action === 'popup' ? vpn.testPopup() : p.action === 'hush' ? vpn.hush() : Promise.reject(new Error('Unknown action')));
                });
                return true;
            }
            return false;
        }
    };
};
module.exports.OpenVpn = OpenVpn;
module.exports.parseState = parseState;
module.exports.HEAD = HEAD;
