#!/usr/bin/env python3
"""End-to-end tests against the real OpenVPN server, in network namespaces: a TV behind a home router, and an internet with
a VPN server and a web server that answers with the address it sees. Root only.   e2e.py DLL_DIR DOTNET [name...]"""
import os, subprocess, sys, time, json, shutil, signal, re
HERE = os.path.dirname(os.path.abspath(__file__)); PLUGIN = os.path.join(HERE, '..', '..', 'plugins', 'openvpn')
DLL = os.path.join(sys.argv[1], 'vetro-ovpn.dll'); DOTNET = sys.argv[2]; ONLY = sys.argv[3:]
W = '/tmp/ovtest'; PKI = W + '/pki'; D = W + '/opt'; R = W + '/run'
def sh(c, check=True, **k):
    r = subprocess.run(c, shell=True, capture_output=True, text=True, **k)
    if check and r.returncode: raise SystemExit('FAILED: %s\n%s%s' % (c, r.stdout, r.stderr))
    return r.stdout.strip()
def ns(n, c, **k): return sh('ip netns exec %s %s' % (n, c), **k)
def read(p):
    with open(p) as f: return f.read()

def topology():
    for n in ('tv', 'home', 'net'): sh('ip netns del ' + n, check=False); sh('ip netns add ' + n); ns(n, 'ip link set lo up')
    sh('ip link add tv0 netns tv type veth peer name lan0 netns home'); sh('ip link add wan0 netns home type veth peer name net0 netns net')
    ns('tv', 'ip addr add 192.168.50.2/24 dev tv0'); ns('tv', 'ip link set tv0 up'); ns('home', 'ip addr add 192.168.50.1/24 dev lan0'); ns('home', 'ip link set lan0 up')
    ns('home', 'ip addr add 203.0.113.1/24 dev wan0'); ns('home', 'ip link set wan0 up'); ns('net', 'ip addr add 203.0.113.10/24 dev net0'); ns('net', 'ip link set net0 up')
    ns('tv', 'ip route add default via 192.168.50.1'); ns('home', 'ip route add default via 203.0.113.10'); ns('net', 'ip addr add 198.51.100.1/32 dev lo')
    ns('home', 'sysctl -qw net.ipv4.ip_forward=1'); ns('home', 'iptables -t nat -A POSTROUTING -o wan0 -j MASQUERADE')
    ns('net', 'sysctl -qw net.ipv4.ip_forward=1')
    for a in ('all', 'default', 'tv0'): ns('tv', 'sysctl -qw net.ipv4.conf.%s.rp_filter=1' % a)      # the strict setting, in case a TV has it
    web = W + '/web.py'
    with open(web, 'w') as f: f.write('''
import http.server, sys
class H(http.server.BaseHTTPRequestHandler):
    def do_GET(s):
        big = s.path.startswith('/big'); b = b'x' * 60000000 if big else s.client_address[0].encode()
        s.send_response(200); s.send_header('Content-Length', str(len(b))); s.end_headers(); s.wfile.write(b)
    def do_POST(s):
        n = int(s.headers['Content-Length']); got = 0
        while got < n: got += len(s.rfile.read(min(65536, n - got)))
        s.send_response(200); s.send_header('Content-Length', '2'); s.end_headers(); s.wfile.write(b'ok')
    def log_message(*a): pass
import socketserver
class S(socketserver.ThreadingTCPServer): allow_reuse_address = True; daemon_threads = True      # HTTPServer looks its own name up first
S((sys.argv[1], int(sys.argv[2])), H).serve_forever()''')
    global procs; procs = []
    for n, ip, port in (('net', '198.51.100.1', 80), ('home', '192.168.50.1', 80), ('tv', '0.0.0.0', 8099)):
        procs.append(subprocess.Popen(['ip', 'netns', 'exec', n, 'python3', web, ip, str(port)], stdout=subprocess.DEVNULL, stderr=open(W + '/web.log', 'a')))
    # Two DNS servers with different answers: the router's and the VPN's.
    procs.append(subprocess.Popen('ip netns exec home dnsmasq -k -p 53 --listen-address=192.168.50.1 --bind-interfaces -h -R --address=/who.test/1.1.1.1 --address=/vpn.test/203.0.113.10 --pid-file=%s/d1' % W, shell=True, start_new_session=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
    ns('net', 'ip addr add 10.0.0.243/32 dev lo')
    procs.append(subprocess.Popen('ip netns exec net dnsmasq -k -p 53 --listen-address=10.0.0.243 --bind-interfaces -h -R --address=/who.test/2.2.2.2 --pid-file=%s/d2' % W, shell=True, start_new_session=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
    with open(W + '/dns.py', 'w') as f: f.write('''
import socket, sys
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM); s.settimeout(4)
s.sendto(b"\\x12\\x34\\x01\\x00\\x00\\x01\\x00\\x00\\x00\\x00\\x00\\x00\\x03who\\x04test\\x00\\x00\\x01\\x00\\x01", (sys.argv[1], 53))
try: print(".".join(str(x) for x in s.recv(512)[-4:]))
except Exception as e: print("none")''')

SERVER = '''dev tun
topology subnet
server 10.8.0.0 255.255.255.0
ca {p}/ca.crt
cert {p}/server.crt
key {p}/server.key
dh {p}/dh.pem
keepalive 2 8
script-security 3
auth-user-pass-verify {w}/auth.sh via-env
verify-client-cert none
username-as-common-name
duplicate-cn
verb 4
push "redirect-gateway def1"
push "dhcp-option DNS 10.0.0.243"
'''
CLIENT = '''client
dev tun
remote {host} {port}
resolv-retry infinite
nobind
persist-key
persist-tun
tls-client
remote-cert-tls server
auth-user-pass
verb 1
<ca>
{ca}</ca>
'''
class Vpn:
    def __init__(s, server='', client='', proto='udp', port=1198, cert='server', base=None, login=('p1234567', 'pa ss"w\u00f6rd'), args='', ca='ca', host='203.0.113.10'):
        s.port, s.proto, s.log = port, proto, W + '/server.log'
        with open(W + '/auth.sh', 'w') as f: f.write('#!/bin/sh\n[ "$username" = p1234567 ] && [ "$(printf %s "$password" | md5sum | cut -c1-32)" = ' + sh("printf %s 'pa ss\"w\u00f6rd' | md5sum | cut -c1-32") + ' ] && exit 0\n[ -n "$tls_id_0" ] && [ -n "$common_name" ] && exit 1\nexit 1\n')
        os.chmod(W + '/auth.sh', 0o755)
        s.conf = (base or SERVER).format(p=PKI, w=W).replace('server.crt', cert + '.crt').replace('server.key', cert + '.key') + 'port %d\nproto %s\n' % (port, 'tcp-server' if proto == 'tcp' else proto) + server.format(p=PKI)
        s.srv = None; s.start_server()
        shutil.rmtree(D, True); os.makedirs(D + '/profiles'); shutil.rmtree(R, True); os.makedirs(R)
        for n in ('net.sh',): shutil.copy(os.path.join(PLUGIN, n), D)
        shutil.copy(os.path.join(PLUGIN, 'popup.sh'), D)
        with open(W + '/dotnet', 'w') as f: f.write('''#!/bin/sh
# Messages are only noted down; one that stays leaves a process behind, as the real one does.
[ "$2" = toast ] || exec %s "$@"
echo "$3 $4 $5" >> %s/popups; echo $$ > "$7"
[ "$6" = 0 ] && while sleep 0.3; do :; done
''' % (DOTNET, W))
        os.chmod(W + '/dotnet', 0o755); os.environ['DOTNET'] = W + '/dotnet'
        if os.path.exists(W + '/popups'): os.remove(W + '/popups')
        with open(D + '/profiles/pia.ovpn', 'w') as f: f.write(CLIENT.format(host=host, port=port, ca=read(PKI + '/%s.crt' % ca)) + 'proto %s\n' % proto + client)
        if login:
            with open(D + '/profiles/pia.auth', 'w') as f: f.write(login[0] + '\n' + login[1] + '\n')
        s.args = args; s.start()
    def start_server(s):
        with open(W + '/server.conf', 'w') as f: f.write(s.conf)
        s.srv = subprocess.Popen(['ip', 'netns', 'exec', 'net', 'openvpn', '--config', W + '/server.conf'], stdout=open(s.log, 'a'), stderr=subprocess.STDOUT); time.sleep(0.6)
        if s.srv.poll() is not None: raise SystemExit('server did not start:\n' + sh('tail -20 ' + s.log))
    def stop_server(s, sig=signal.SIGKILL): s.srv.send_signal(sig); s.srv.wait()
    def start(s):
        s.p = subprocess.Popen('exec ip netns exec tv %s %s up --dir %s --run %s --name pia --profile %s/profiles/pia %s' % (DOTNET, DLL, D, R, D, s.args), shell=True, stdout=open(W + '/client.log', 'w'), stderr=subprocess.STDOUT)
    def status(s):
        try: return json.loads(read(R + '/status'))
        except Exception: return {}
    def wait(s, state, t=20):
        end = time.time() + t
        while time.time() < end:
            if s.status().get('state') == state: return True
            if s.p.poll() is not None: break
            time.sleep(0.1)
        raise AssertionError('not %s: %s\n--- client\n%s\n--- server\n%s' % (state, s.status(), read(W + '/client.log')[-3000:], sh('tail -25 ' + s.log)))
    def stop(s):
        open(R + '/stop', 'w').close()
        try: s.p.wait(10)
        except subprocess.TimeoutExpired: s.p.kill(); raise AssertionError('did not stop')
        finally: s.stop_server()
    def showing(s): return ns('tv', 'sh -c \'kill -0 $(cat %s/stays) 2>/dev/null && echo yes\'' % R, check=False) == 'yes'
    def dismiss(s): sh('kill -9 $(cat %s/stays)' % R)
    def popups(s): return read(W + '/popups').strip().split('\n') if os.path.exists(W + '/popups') else []

def web(host='198.51.100.1', port=80, t=4, n='tv', path=''):
    return ns(n, 'curl --noproxy %s -s --max-time %s http://%s:%s/%s' % (host, t, host, port, path), check=False)
def dns(server): return ns('tv', 'python3 %s/dns.py %s' % (W, server))
def clean():
    r = ns('tv', 'ip rule') + ns('tv', 'iptables-save') + ns('tv', 'ip6tables-save') + ns('tv', 'ip link') + ns('tv', 'ip route show table all')
    assert 'VETRO' not in r and 'ovpntun' not in r and '309' not in ns('tv', 'ip rule'), r
def through(): 
    a = web(); assert a.startswith('10.8.0.'), 'web saw %r\n%s\n%s' % (a, read(W + '/client.log'), sh('tail -20 ' + W + '/server.log'))
    assert dns('192.168.50.1') == '2.2.2.2', 'router DNS not redirected'; assert dns('8.8.8.8') == '2.2.2.2'
    assert web('192.168.50.1') == '192.168.50.2', 'home network lost'
def basic(**k):
    v = Vpn(**k); v.wait('up'); through(); c = v.status()['cipher']
    ns('tv', 'curl --noproxy 198.51.100.1,203.0.113.10,192.168.50.1,192.168.50.2,localhost -s --max-time 30 -o /dev/null http://198.51.100.1/big'); sh('head -c 20000000 /dev/zero > %s/up' % W); assert ns('tv', 'curl --noproxy 198.51.100.1,203.0.113.10,192.168.50.1,192.168.50.2,localhost -s --max-time 30 --data-binary @%s/up http://198.51.100.1/' % W) == 'ok'
    v.stop(); clean(); return c

T = {}
def test(f): T[f.__name__] = f; return f
AEAD = 'cipher AES-128-CBC\nauth SHA1\ndata-ciphers AES-128-GCM:AES-256-GCM:AES-128-CBC\n'
CBC = 'cipher AES-128-CBC\nauth %s\ndata-ciphers AES-128-CBC\n'
PIAC = 'cipher aes-128-cbc\nauth sha1\ncompress\nreneg-sec 0\ndisable-occ\n'
@test
def pia_like_gcm(): return basic(server=AEAD + 'compress\nallow-compression yes\n', client=PIAC)
@test
def pia_like_cbc(): return basic(server=CBC % 'SHA1' + 'compress\nallow-compression yes\n', client=PIAC)
@test
def pia_like_push_comp_lzo_no(): return basic(server=AEAD + 'comp-lzo no\npush "comp-lzo no"\nallow-compression yes\n', client=PIAC)
@test
def cbc_sha256(): return basic(server=CBC % 'SHA256', client='cipher AES-128-CBC\nauth SHA256\n')
@test
def cbc256_sha512(): return basic(server='cipher AES-256-CBC\ndata-ciphers AES-256-CBC\nauth SHA512\n', client='cipher AES-256-CBC\nauth SHA512\n')
@test
def server_without_negotiation(): return basic(server='cipher AES-256-CBC\ndata-ciphers AES-256-CBC\nauth SHA1\npush-remove cipher\npush "peer-id 0"\n'.replace('push-remove cipher\npush "peer-id 0"\n', ''), client='cipher AES-256-CBC\npull-filter ignore "cipher"\n')
@test
def tls_auth_direction(): return basic(server=AEAD + 'tls-auth {p}/ta.key 0\n', client='cipher AES-128-CBC\nkey-direction 1\n<tls-auth>\n' + read(PKI + '/ta.key') + '</tls-auth>\n')
@test
def tls_auth_sha512(): return basic(server='auth SHA512\ntls-auth {p}/ta.key\n', client='auth SHA512\n<tls-auth>\n' + read(PKI + '/ta.key') + '</tls-auth>\n')
@test
def tls_crypt(): return basic(server='tls-crypt {p}/ta.key\n', client='<tls-crypt>\n' + read(PKI + '/ta.key') + '</tls-crypt>\n')
@test
def tls_crypt_v2(): return basic(server='tls-crypt-v2 {p}/v2s.key\n', client='<tls-crypt-v2>\n' + read(PKI + '/v2c.key') + '</tls-crypt-v2>\n')
@test
def tcp(): return basic(server=AEAD, client=PIAC.replace('compress\n', ''), proto='tcp', port=443)
@test
def tcp_cbc_stub_v2(): return basic(server=CBC % 'SHA1' + 'compress stub-v2\npush "compress stub-v2"\nallow-compression yes\n', client='cipher AES-128-CBC\n', proto='tcp', port=443)
@test
def tls12_only(): return basic(server=AEAD + 'tls-version-max 1.2\n', client=PIAC.replace('compress\n', ''))
def cert(name):
    base = SERVER.replace('script-security 3\nauth-user-pass-verify {w}/auth.sh via-env\nverify-client-cert none\nusername-as-common-name\n', '')
    v = Vpn(base=base, client='pull-filter ignore "nothing"\n<cert>\n%s</cert>\n<key>\n%s</key>\n' % (read(PKI + '/%s.crt' % name), read(PKI + '/%s.key' % name)), login=None, args='')
    return v
@test
def client_certificates():
    global CLIENT; old = CLIENT; CLIENT = CLIENT.replace('auth-user-pass\n', '')
    try:
        for n in ('client', 'ecclient'): v = cert(n); v.wait('up'); through(); v.stop(); clean()
    finally: CLIENT = old
@test
def net30_topology(): 
    v = Vpn(base=SERVER.replace('topology subnet', 'topology net30'), server=AEAD, client=PIAC.replace('compress\n', '')); v.wait('up'); through(); v.stop(); clean()
@test
def server_renews_keys(): return renew(AEAD + 'reneg-sec 6 6\n', PIAC.replace('compress\n', ''))
@test
def client_renews_keys(): return renew(CBC % 'SHA1' + 'reneg-sec 0\n', 'cipher AES-128-CBC\nreneg-sec 6\n')
def renew(srv, cli):
    v = Vpn(server=srv, client=cli); v.wait('up')
    p = subprocess.Popen('ip netns exec tv ping -i 0.2 -w 60 198.51.100.1', shell=True, stdout=subprocess.PIPE, text=True); time.sleep(62)
    out = p.communicate()[0]; loss = re.search(r'([\d.]+)% packet loss', out).group(1); log = read(W + '/client.log'); n = log.count('keys renewed')
    assert n >= 4 and log.count('connected:') == 1 and float(loss) < 1, (n, loss, log); through(); v.stop(); clean(); return '%d renewals, %s%% lost' % (n, loss)
@test
def hostname_server():
    os.environ['VETRO_OVPN_DNS'] = '192.168.50.1'                       # the home dnsmasq; the resolver must use it, not the system resolver
    try:
        v = Vpn(server=AEAD, client=PIAC.replace('compress\n', ''), host='vpn.test'); v.wait('up', 30)
        assert 'resolved vpn.test to 203.0.113.10' in read(W + '/client.log'), 'did not resolve by itself'
        through(); v.stop(); clean()
    finally: del os.environ['VETRO_OVPN_DNS']
    return 'resolved vpn.test with its own DNS query'
@test
def wrong_password():
    v = Vpn(server=AEAD, client=PIAC.replace('compress\n', ''), login=('p1234567', 'no')); rc = v.p.wait(20); s = v.status(); v.stop_server(); clean()
    assert rc == 4 and s['state'] == 'failed' and 'refused the user name' in s['error'], (rc, s); return s['error']
@test
def impostors():
    out = []
    for c in ('fakeserver', 'wrongkind'):
        v = Vpn(server=AEAD, cert=c, client=PIAC); rc = v.p.wait(20); s = v.status(); log = read(v.log)[-6000:]; v.stop_server(); clean(); assert rc == 5 and s['state'] == 'failed', (rc, s, read(W + '/client.log')); assert "username" not in log.split('Initialization Sequence Completed')[-1], log; out.append(s['error'])
    v = Vpn(server=AEAD, client=PIAC + 'verify-x509-name roma401 name\n'); rc = v.p.wait(20); s = v.status(); v.stop_server(); clean(); assert rc == 5, s; out.append(s['error'])
    v = Vpn(server=AEAD, client=PIAC.replace('compress\n', '') + 'verify-x509-name milano401 name\n'); v.wait('up'); v.stop()
    v = Vpn(server=AEAD, client=PIAC.replace('compress\n', '') + 'verify-x509-name "C=US, ST=CA, O=Test Internet Access, CN=milano401"\n'); v.wait('up'); v.stop(); return out
@test
def drop_with_kill_switch():
    v = Vpn(server=AEAD, client=PIAC.replace('compress\n', ''), args='--killswitch'); v.wait('up'); through()
    v.stop_server(); t = time.time(); v.wait('reconnecting', 40); d = time.time() - t
    assert web(t=2) == '', 'leaked'; assert web('192.168.50.1') == '192.168.50.2'; assert web('192.168.50.2', 8099, n='home') == '192.168.50.1', 'dashboard lost'
    time.sleep(12); assert v.popups() == ['off VPN disconnected Internet is blocked until it reconnects'], v.popups(); assert v.showing(), 'the message did not stay'; assert web(t=2) == '', 'leaked later'; assert dns('192.168.50.1') == 'none'
    v.start_server(); v.wait('up', 40); through(); time.sleep(0.5); assert re.match(r'ok VPN connected again pia \u00b7 203\.0\.113\.10:1198\. It was off for less than a minute\.$', v.popups()[1]) and len(v.popups()) == 2, v.popups(); assert v.showing(), 'an unread message went away'; v.dismiss(); v.stop(); clean(); return 'noticed after %.0f s' % d
@test
def drop_without_kill_switch():
    v = Vpn(server=AEAD, client=PIAC.replace('compress\n', '')); v.wait('up'); through(); v.stop_server(); v.wait('reconnecting', 40); time.sleep(12)
    a = web(); assert a == '203.0.113.1', a; assert dns('192.168.50.1') == '1.1.1.1'; assert len(v.popups()) == 1 and 'normal connection' in v.popups()[0] and v.showing(); v.dismiss()
    v.start_server(); v.wait('up', 40); through(); time.sleep(0.5); assert len(v.popups()) == 2 and not v.showing(), v.popups(); v.stop(); clean()
@test
def short_blip_is_quiet():
    v = Vpn(server=AEAD, client=PIAC.replace('compress\n', '')); v.wait('up'); v.stop_server(signal.SIGTERM); v.start_server(); time.sleep(8); v.wait('up', 20); through(); assert v.popups() == [], v.popups(); v.stop(); clean()
@test
def stop_by_signal_and_crash():
    v = Vpn(server=AEAD, client=PIAC.replace('compress\n', ''), args='--killswitch'); v.wait('up'); v.p.send_signal(signal.SIGTERM); v.p.wait(10); clean(); v.start(); v.wait('up'); v.p.kill(); v.p.wait(); assert web(t=2) == ''
    ns('tv', 'sh %s/net.sh down' % D); clean(); assert web() == '203.0.113.1'; v.stop_server()
@test
def vpn_neighbours_cannot_reach_tv():
    v = Vpn(server=AEAD, client=PIAC.replace('compress\n', '')); v.wait('up'); a = v.status()['address']; assert web(a, 8099, n='net', t=2) == '', 'dashboard open to the VPN'; assert ns('net', 'ping -c1 -W2 ' + a, check=False).count('1 received') == 0; through(); v.stop(); clean()
@test
def split_tunnel():
    v = Vpn(base=SERVER.replace('push "redirect-gateway def1"\n', 'push "route 198.51.100.0 255.255.255.0"\n').replace('push "dhcp-option DNS 10.0.0.243"\n', ''), server=AEAD, client=PIAC.replace('compress\n', ''), args='--killswitch'); v.wait('up')
    assert web().startswith('10.8.0.'); assert web('203.0.113.10', 80, t=1) == ''; assert dns('192.168.50.1') == '1.1.1.1'; assert 'kill switch not used' in read(W + '/client.log'); v.stop(); clean()
@test
def home_dns():
    v = Vpn(server=AEAD, client=PIAC.replace('compress\n', ''), args='--killswitch --home-dns'); v.wait('up'); assert web().startswith('10.8.0.'); assert dns('192.168.50.1') == '1.1.1.1', 'AdGuard is bypassed'; v.stop_server(); v.wait('reconnecting', 40); assert web(t=2) == '' and dns('192.168.50.1') == '1.1.1.1'; open(R + '/stop', 'w').close(); v.p.wait(10); clean()
@test
def routes_wiped():
    v = Vpn(server=AEAD, client=PIAC.replace('compress\n', '')); v.wait('up'); ns('tv', 'ip rule del pref 30902'); time.sleep(33); through(); v.stop(); clean()
@test
def bad_network():
    if subprocess.run('ip netns exec home tc qdisc add dev wan0 root netem loss 8% delay 40ms 15ms reorder 10%', shell=True, capture_output=True).returncode: return 'skipped: no netem here'
    try:
        for i in range(4): v = Vpn(server=AEAD + 'keepalive 4 30\n', client=PIAC.replace('compress\n', '')); v.wait('up', 45); assert web(t=20).startswith('10.8.0.'); v.stop(); clean()
    finally: ns('home', 'tc qdisc del dev wan0 root')

@test
def impostor_with_its_authority():
    with open(PKI + '/chain.crt', 'w') as f: f.write(read(PKI + '/fakeserver.crt') + read(PKI + '/evil.crt'))
    shutil.copy(PKI + '/fakeserver.key', PKI + '/chain.key'); v = Vpn(server=AEAD, cert='chain', client=PIAC); rc = v.p.wait(20); s = v.status(); v.stop_server(); clean(); assert rc == 5, s; return s['error']
@test
def whole_shard():
    v = Vpn(server=AEAD + 'compress\nallow-compression yes\n', client=PIAC); v.wait('up'); v.p.terminate(); v.p.wait(10)      # only the server is wanted
    r = subprocess.run(['ip', 'netns', 'exec', 'tv', 'node', HERE + '/shard.e2e.cjs', os.environ.get('OVPN', HERE + '/pia-like.ovpn'), PKI + '/ca.crt'], capture_output=True, text=True, timeout=300)
    v.stop_server(); assert r.returncode == 0, r.stdout + r.stderr; clean(); print(r.stderr.rstrip()); return r.stdout.strip()

os.makedirs(W + '/uep', exist_ok=True)
with open(W + '/uep/sh', 'w') as f: f.write('#!/bin/dash\n# UEP stand-in: refuse an unsigned script given by path; allow stdin (-s) and -c.\nfor a in "$@"; do case "$a" in -s|-c) break;; -*) ;; *.sh) echo "[uep][bash] the file is NOT signed!! : $a" >&2; exit 126;; *) break;; esac; done\nexec /bin/dash "$@"\n')
os.chmod(W + '/uep/sh', 0o755); os.environ['VETRO_OVPN_SH'] = W + '/uep/sh'
if not os.path.exists(PKI + '/dh.pem'): sh('sh %s/pki.sh %s' % (HERE, PKI))
topology(); time.sleep(1.5); bad = 0
try:
    assert web() == '203.0.113.1' and dns('192.168.50.1') == '1.1.1.1', 'test network broken: %r %r' % (web(), dns('192.168.50.1'))
    for n, f in T.items():
        if ONLY and n not in ONLY: continue
        t = time.time()
        try: r = f(); print('ok    %-32s %4.0fs  %s' % (n, time.time() - t, r or ''), flush=True)
        except (Exception, SystemExit) as e:
            bad += 1; print('FAIL  %s: %s' % (n, e), flush=True)
            sh('pkill -9 -f "[v]etro-ovpn.dll up"; pkill -9 -x openvpn; sleep 1', check=False); ns('tv', 'sh %s/net.sh down' % D, check=False)
finally:
    for p in procs: p.kill()
    sh('pkill -9 dnsmasq', check=False)
    for n in ('tv', 'home', 'net'): sh('ip netns del ' + n, check=False)
print('%d failed' % bad if bad else 'all passed'); sys.exit(bad > 0)
