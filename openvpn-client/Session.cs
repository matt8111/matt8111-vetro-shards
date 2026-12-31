using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace VetroOvpn
{
    enum Fail { Stopped, Network, Server, Certificate, Login, Unsupported }

    class SessionEnd : Exception
    {
        public readonly Fail Kind;
        public SessionEnd(Fail kind, string why) : base(why) { Kind = kind; }
    }

    // ---- Transport ------------------------------------------------------------------------------------------------------

    class Transport : IDisposable
    {
        readonly Socket s; readonly bool tcp; readonly object writing = new object();
        readonly byte[] frame = new byte[4096];

        public Transport(IPEndPoint to, bool tcp, int connectMs)
        {
            this.tcp = tcp;
            s = new Socket(AddressFamily.InterNetwork, tcp ? SocketType.Stream : SocketType.Dgram, tcp ? ProtocolType.Tcp : ProtocolType.Udp);
            try
            {
                s.ReceiveBufferSize = s.SendBufferSize = 1 << 20;
                s.ReceiveTimeout = 1000;
                if (tcp)
                {
                    s.NoDelay = true;
                    var r = s.BeginConnect(to, null, null);
                    if (!r.AsyncWaitHandle.WaitOne(connectMs)) throw new SocketException((int)SocketError.TimedOut);
                    s.EndConnect(r);
                }
                else s.Connect(to);
            }
            catch { s.Dispose(); throw; }
        }

        public void Send(byte[] b, int n)
        {
            if (!tcp) { try { s.Send(b, 0, n, SocketFlags.None); } catch (SocketException) { } return; }   // lost like any datagram; the timers notice
            lock (writing)
            {
                frame[0] = (byte)(n >> 8); frame[1] = (byte)n;
                Buffer.BlockCopy(b, 0, frame, 2, n);
                for (int at = 0; at < n + 2;) at += s.Send(frame, at, n + 2 - at, SocketFlags.None);
            }
        }

        // Receives wait at most a second at a time: closing a socket while another thread waits on it hangs on .NET Core 3.1.
        bool Fill(byte[] b, int n)
        {
            for (int at = 0; at < n;)
            {
                int r = s.Receive(b, at, n - at, SocketFlags.None, out SocketError e);
                if (closed) return false;
                if (e == SocketError.TimedOut || e == SocketError.WouldBlock || e == SocketError.Interrupted) continue;
                if (e != SocketError.Success || r <= 0) return false;
                at += r;
            }
            return true;
        }

        /// <summary>The next packet's length, 0 for none yet, -1 when the connection is over. A UDP error (the server's port closed) counts as none.</summary>
        public int Receive(byte[] b)
        {
            if (!tcp)
            {
                int r = s.Receive(b, 0, b.Length, SocketFlags.None, out SocketError e);
                if (closed) return -1;
                if (e == SocketError.Success) return r;
                if (e != SocketError.TimedOut && e != SocketError.WouldBlock) Thread.Sleep(50);
                return 0;
            }
            if (!Fill(b, 2)) return -1;
            int n = b[0] << 8 | b[1];
            return n == 0 || n > b.Length || !Fill(b, n) ? -1 : n;
        }

        volatile bool closed;
        public readonly ManualResetEventSlim Quiet = new ManualResetEventSlim();          // set when nobody receives any more
        public void Dispose()
        {
            closed = true;
            if (tcp) try { s.Shutdown(SocketShutdown.Both); } catch (SocketException) { }
            Quiet.Wait(2500);
            try { s.Dispose(); } catch (SocketException) { }
        }
    }

    // ---- The control channel: TLS over numbered, acknowledged packets ---------------------------------------------------

    /// <summary>What the TLS library reads and writes: received control payloads in order, and a way to queue new ones.</summary>
    class ControlStream : Stream
    {
        readonly Queue<byte[]> incoming = new Queue<byte[]>();
        readonly Action<byte[]> send; readonly int max;
        int offset; bool closed;

        public ControlStream(Action<byte[]> send, int max) { this.send = send; this.max = max; }
        public void Feed(byte[] b) { lock (incoming) { incoming.Enqueue(b); Monitor.PulseAll(incoming); } }
        public void End() { lock (incoming) { closed = true; Monitor.PulseAll(incoming); } }

        public override int Read(byte[] b, int at, int n)
        {
            lock (incoming)
            {
                while (incoming.Count == 0) { if (closed) return 0; Monitor.Wait(incoming); }
                byte[] first = incoming.Peek();
                int k = Math.Min(n, first.Length - offset);
                Buffer.BlockCopy(first, offset, b, at, k);
                offset += k;
                if (offset == first.Length) { incoming.Dequeue(); offset = 0; }
                return k;
            }
        }

        public override void Write(byte[] b, int at, int n)
        {
            for (; n > 0; at += max, n -= max) send(Bytes.Slice(b, at, Math.Min(n, max)));
        }

        public override void Flush() { }
        public override bool CanRead { get { return true; } }
        public override bool CanWrite { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
    }

    /// <summary>What the server told the client to use (PUSH_REPLY), after the file's own pull-filter lines.</summary>
    class Pushed
    {
        public string Address; public int Prefix = 32; public string Peer;
        public int PeerId = -1, Ping, PingRestart = -1, TunMtu;
        public string Cipher; public Framing? Framing; public bool Redirect;
        public string AuthToken;
        public readonly List<string> Dns = new List<string>(), Routes = new List<string>();

        public static Pushed Parse(string reply, Config c)
        {
            var p = new Pushed();
            bool subnet = false; string a1 = null, a2 = null;
            foreach (var raw in reply.Split(','))
            {
                string o = raw.Trim();
                if (o.Length == 0) continue;
                bool skip = false;
                foreach (var f in c.PullFilters)
                    if (o.StartsWith(f.Value, StringComparison.Ordinal))
                    {
                        if (f.Key == "reject") throw new SessionEnd(Fail.Server, "The server sent '" + f.Value + "', which the file rejects");
                        skip = f.Key == "ignore";
                        break;
                    }
                if (skip) continue;
                var w = Config.Words(o);
                if (w.Length == 0) continue;
                string a = w.Length > 1 ? w[1] : null; int n;
                switch (w[0])
                {
                    case "ifconfig": if (w.Length > 2 && Net.IsV4(w[1]) && Net.IsV4(w[2])) { a1 = w[1]; a2 = w[2]; } break;
                    case "topology": subnet = a == "subnet"; break;
                    case "peer-id": if (int.TryParse(a, out n) && n >= 0 && n < 0xffffff) p.PeerId = n; break;
                    case "cipher": p.Cipher = a == null ? null : a.ToUpperInvariant(); break;
                    case "ping": if (int.TryParse(a, out n) && n >= 0) p.Ping = n; break;
                    case "ping-restart": if (int.TryParse(a, out n) && n >= 0) p.PingRestart = n; break;
                    case "tun-mtu": if (int.TryParse(a, out n) && n >= 576) p.TunMtu = n; break;
                    case "comp-lzo": case "compress": p.Framing = Config.FramingOf(w[0], a); break;
                    case "auth-token": p.AuthToken = a; break;
                    case "redirect-gateway": case "redirect-private": if (!c.RouteNoPull && w[0] == "redirect-gateway") p.Redirect = true; break;
                    case "route": { string r = c.RouteNoPull ? null : Net.Cidr(a, w.Length > 2 ? w[2] : null); if (r != null) p.Routes.Add(r); break; }
                    case "dhcp-option": if (!c.RouteNoPull && a == "DNS" && w.Length > 2 && Net.IsV4(w[2])) p.Dns.Add(w[2]); break;
                    case "key-derivation": if (a == "tls-ekm") throw new SessionEnd(Fail.Unsupported, "The server insists on a newer key method (tls-ekm)"); break;
                }
            }
            if (a1 == null) throw new SessionEnd(Fail.Server, "The server gave no address for the tunnel");
            p.Address = a1;
            int mask = Net.Prefix(a2);
            if ((subnet || a2.StartsWith("255.", StringComparison.Ordinal)) && mask > 0) p.Prefix = mask; else p.Peer = a2;
            return p;
        }

        /// <summary>Everything the interface and the routes depend on; when it is unchanged after a reconnection, they stay as they are.</summary>
        public string Layout() { return Address + "/" + Prefix + ">" + Peer + "|" + Redirect + "|" + string.Join(",", Routes) + "|" + string.Join(",", Dns); }
    }

    class Session : IDisposable
    {
        const byte SoftReset = 3, Control = 4, Ack = 5, DataV1 = 6, HardResetClient = 7, HardResetServer = 8, DataV2 = 9, HardResetClientV3 = 10;
        static readonly byte[] PingBytes = { 0x2a, 0x18, 0x7b, 0xf3, 0x64, 0x1e, 0xb4, 0xcb, 0x07, 0xed, 0x2d, 0x0a, 0x98, 0x1f, 0xc7, 0x48 };
        static readonly byte[] ExitBytes = { 0x28, 0x7f, 0x34, 0x6b, 0xd4, 0xef, 0x7a, 0x81, 0x2d, 0x56, 0xb8, 0xd3, 0xaf, 0xc5, 0x45, 0x9c, 6 };

        class Pending { public uint Id; public byte Op; public byte[] Body; public long Due; public int Wait; }

        /// <summary>One negotiation: its own packet numbers, TLS session and data keys. A renegotiation starts another beside it.</summary>
        class Key
        {
            public int Id; public uint NextSend, NextRecv;
            public readonly List<Pending> Out = new List<Pending>();
            public readonly SortedDictionary<uint, byte[]> Early = new SortedDictionary<uint, byte[]>();
            public ControlStream Stream; public SslStream Ssl; public bool Started, WantPush;
            public volatile DataKey Data; public long UseFrom, Made, Began;
        }

        readonly Config cfg; readonly string user, password; readonly bool tcp; readonly Transport net; readonly Guard guard;
        readonly Action<Pushed, string> onUp; readonly Action<byte[], int> onPacket; readonly Action<string> log;
        readonly object gate = new object(), sealing = new object();
        readonly byte[] sid = Bytes.Random(8); byte[] serverSid;
        readonly Key[] keys = new Key[8];
        volatile Key current; volatile Pushed push; volatile SessionEnd end;
        string cipher; Framing framing; byte[][] heads = new byte[8][];
        string token;
        long lastRecv, lastSend; int restartAfter, pingEvery; int idlePings; long lastData;
        public long Received, Sent;
        readonly byte[] sealOut = new byte[2600];

        static long Now { get { return System.Diagnostics.Stopwatch.GetTimestamp() * 1000 / System.Diagnostics.Stopwatch.Frequency; } }

        public Session(Config cfg, string user, string password, Transport net, bool tcp, Action<Pushed, string> onUp, Action<byte[], int> onPacket, Action<string> log)
        {
            this.cfg = cfg; this.user = user; this.password = password; this.net = net; this.tcp = tcp; this.onUp = onUp; this.onPacket = onPacket; this.log = log;
            guard = Guard.For(cfg); framing = cfg.Framing;
        }

        void Over(Fail kind, string why) { lock (gate) { if (end == null) end = new SessionEnd(kind, why); Monitor.PulseAll(gate); } }

        // ---- running ----------------------------------------------------------------------------------------------------

        /// <summary>Connects and carries traffic until something ends it. stop is asked several times a second.</summary>
        public SessionEnd Run(Func<bool> stop)
        {
            long begin = Now; lastRecv = lastSend = lastData = begin;
            new Thread(ReceiveLoop) { IsBackground = true, Name = "net" }.Start();
            lock (gate) { var k = NewKey(0); Queue(k, cfg.WrappedKey != null ? HardResetClientV3 : HardResetClient, new byte[0]); }
            DateTime wall = DateTime.UtcNow; long mono = begin; long pushAt = 0;
            while (true)
            {
                lock (gate) { if (end == null) Monitor.Wait(gate, 100); if (end != null) break; }
                if (stop()) { SayGoodbye(); Over(Fail.Stopped, "Stopped"); break; }
                long now = Now;
                // The TV slept: the wall clock moved and the monotonic one did not. The server has given up on us by then.
                DateTime w = DateTime.UtcNow;
                if ((w - wall).TotalMilliseconds - (now - mono) > 20000 && push != null) { Over(Fail.Network, "The TV woke from standby"); break; }
                wall = w; mono = now;
                lock (gate) foreach (var k in keys) if (k != null) Resend(k, now);

                if (push == null)
                {
                    if (serverSid == null && now - begin > 10000) { Over(Fail.Network, "No answer from the server"); break; }
                    if (now - begin > cfg.HandWindow * 1000L) { Over(Fail.Network, "The server stopped answering during the login"); break; }
                    var k0 = keys[0];
                    if (k0 != null && k0.WantPush && now >= pushAt) { pushAt = now + 3000; Say(k0, "PUSH_REQUEST"); }
                    continue;
                }
                if (pingEvery > 0 && now - lastSend >= pingEvery * 1000L) SendControlData(PingBytes);
                int patience = restartAfter;
                // The server's own keepalives come as often as ours; once seen, three missing in a row are enough to know.
                if (idlePings >= 2 && pingEvery > 0) patience = patience > 0 ? Math.Min(patience, Math.Max(30, pingEvery * 3)) : Math.Max(30, pingEvery * 3);
                if (patience > 0 && now - lastRecv > patience * 1000L) { Over(Fail.Network, "The server stopped answering"); break; }
                var c = current;
                if (c != null)
                {
                    bool due = cfg.RenegSec > 0 && now - c.Made > cfg.RenegSec * 1000L || c.Data.Sent > 0xC0000000;
                    var newest = keys.Where(k => k != null).OrderByDescending(k => k.Began).First();
                    if (due && newest == c) { log("renewing the keys"); lock (gate) { var k = NewKey(c.Id % 7 + 1); Queue(k, SoftReset, new byte[0]); } }
                    if (newest != c && newest.Data == null && now - newest.Began > cfg.HandWindow * 1000L) { Over(Fail.Network, "The server did not renew the keys"); break; }
                    if (newest != c && newest.Data != null && now >= newest.UseFrom) current = newest;
                }
            }
            return end;
        }

        void SayGoodbye() { if (push != null && !tcp) { SendControlData(ExitBytes); Thread.Sleep(50); } }

        public void Dispose()
        {
            net.Dispose();
            lock (gate) foreach (var k in keys) if (k != null) k.Stream.End();
        }

        void ReceiveLoop()
        {
            var p = new byte[4096]; var plain = new byte[4096];
            try
            {
                while (end == null)
                {
                    int n = net.Receive(p);
                    if (n < 0) { Over(Fail.Network, "The server closed the connection"); return; }
                    if (n == 0) continue;
                    int op = p[0] >> 3, id = p[0] & 7;
                    if (op == DataV1 || op == DataV2) Incoming(p, n, op == DataV2 ? 4 : 1, id, plain);
                    else OnControl(p, n, op, id);
                }
            }
            catch (Exception e) { if (end == null) Over(Fail.Network, e is SocketException || e is ObjectDisposedException || e is IOException ? "The connection broke: " + e.Message : "Unexpected: " + e.GetType().Name + ": " + e.Message); }
            finally { net.Quiet.Set(); }
        }

        // ---- data -------------------------------------------------------------------------------------------------------

        void Incoming(byte[] p, int n, int hn, int id, byte[] plain)
        {
            var k = keys[id]; var d = k == null ? null : k.Data;
            if (d == null || n <= hn) return;
            int len = d.Open(p, n, hn, plain);
            if (len <= 0) return;
            lastRecv = Now;
            int at = 0;
            switch (framing)
            {
                case Framing.Prefix:
                    if (plain[0] != 0xfa) { Compressed(plain[0]); return; }
                    at = 1; len--; break;
                case Framing.Swap:
                    if (plain[0] != 0xfb) { Compressed(plain[0]); return; }
                    plain[0] = plain[len - 1]; len--; break;
                case Framing.V2:
                    if (plain[0] == 0x50) { if (len < 2 || plain[1] != 0) { Compressed(plain[1]); return; } at = 2; len -= 2; }
                    break;
            }
            if (len <= 0) return;
            if (len == 16 && plain[at] == PingBytes[0] && new ReadOnlySpan<byte>(plain, at, 16).SequenceEqual(PingBytes)) { if (lastRecv - lastData > pingEvery * 900L) idlePings++; return; }
            lastData = lastRecv;
            Received += len;
            if (plain[at] >> 4 != 4) return;                                             // IPv4 only
            if (at > 0) Buffer.BlockCopy(plain, at, plain, 0, len);
            onPacket(plain, len);
        }

        bool saidCompressed;
        void Compressed(byte b)
        {
            if (saidCompressed) return;
            saidCompressed = true;
            Over(Fail.Unsupported, "The server compresses its traffic (0x" + b.ToString("x2", CultureInfo.InvariantCulture) + "), which is not supported");
        }

        /// <summary>Sends buf[at..at+n), which must have DataKey.Head bytes free before it and 32 after. Dropped while there is no key.</summary>
        public void Send(byte[] buf, int at, int n)
        {
            var k = current;
            if (k == null || push == null || end != null) return;
            lock (sealing)
            {
                switch (framing)
                {
                    case Framing.Prefix: buf[--at] = 0xfa; n++; break;
                    case Framing.Swap: buf[at + n++] = buf[at]; buf[at] = 0xfb; break;
                    case Framing.V2: if (buf[at] == 0x50) { buf[--at] = 0; buf[--at] = 0x50; n += 2; } break;
                }
                int len = k.Data.Seal(buf, at, n, heads[k.Id], sealOut);
                net.Send(sealOut, len);
            }
            lastSend = Now;
        }

        void SendControlData(byte[] what)
        {
            var b = new byte[DataKey.Head + what.Length + 64];
            Buffer.BlockCopy(what, 0, b, DataKey.Head, what.Length);
            try { Send(b, DataKey.Head, what.Length); } catch (Exception e) when (e is SocketException || e is ObjectDisposedException) { }
        }

        // ---- control packets --------------------------------------------------------------------------------------------

        Key NewKey(int id)
        {
            var k = new Key { Id = id, Began = Now };
            k.Stream = new ControlStream(b => { lock (gate) Queue(k, Control, b); }, 1100 - guard.Overhead);
            var old = keys[id];
            if (old != null) old.Stream.End();
            keys[id] = k;
            return k;
        }

        void Queue(Key k, byte op, byte[] body) { k.Out.Add(new Pending { Id = k.NextSend++, Op = op, Body = body, Wait = 1000 }); Resend(k, Now); }

        void Resend(Key k, long now)
        {
            for (int i = 0; i < k.Out.Count && i < 4; i++)                              // at most four unacknowledged at a time
            {
                var p = k.Out[i];
                if (p.Due > now) continue;
                p.Due = now + p.Wait; p.Wait = Math.Min(p.Wait * 2, 8000);
                byte[] rest = Bytes.Join(new byte[] { 0 }, Bytes.U32(p.Id), p.Body);
                byte[] w = guard.Wrap((byte)(p.Op << 3 | k.Id), sid, rest);
                if (p.Op == HardResetClientV3) w = Bytes.Join(w, cfg.WrappedKey);
                try { net.Send(w, w.Length); } catch (Exception e) when (e is SocketException || e is ObjectDisposedException) { Over(Fail.Network, "The connection broke: " + e.Message); }
            }
        }

        void OnControl(byte[] p, int n, int op, int id)
        {
            if (op != HardResetServer && op != SoftReset && op != Control && op != Ack) return;
            byte[] rest = guard.Unwrap(p, n);
            if (rest == null || rest.Length < 1) return;
            byte[] from = Bytes.Slice(p, 1, 8);
            lock (gate)
            {
                int acks = rest[0], at = 1;
                if (rest.Length < 1 + acks * 4 + (acks > 0 ? 8 : 0)) return;
                if (acks > 0 && !Bytes.Slice(rest, 1 + acks * 4, 8).SequenceEqual(sid)) return;
                if (serverSid == null) { if (op != HardResetServer || acks == 0) return; serverSid = from; }
                else if (!from.SequenceEqual(serverSid)) return;
                var k = keys[id];
                if (op == SoftReset && (k == null || k.Started && k.NextRecv > 0 && Now - k.Began > 60000))
                {
                    if (push == null || id == 0 || k != null && k == current) return;
                    log("the server renews the keys");
                    k = NewKey(id);
                    Queue(k, SoftReset, new byte[0]);
                }
                if (k == null) return;
                for (int i = 0; i < acks; i++, at += 4) { uint a = Bytes.U32(rest, at); k.Out.RemoveAll(o => o.Id == a); }
                if (acks > 0) at += 8;
                lastRecv = Now;
                if (op != Ack)
                {
                    if (rest.Length < at + 4) return;
                    uint pid = Bytes.U32(rest, at);
                    if (pid >= k.NextRecv + 16) return;                                   // too far ahead: it will be sent again
                    byte[] ack = guard.Wrap((byte)(Ack << 3 | id), sid, Bytes.Join(new byte[] { 1 }, Bytes.U32(pid), serverSid));
                    net.Send(ack, ack.Length);
                    if (pid >= k.NextRecv && !k.Early.ContainsKey(pid)) k.Early[pid] = Bytes.Slice(rest, at + 4, rest.Length - at - 4);
                    while (k.Early.TryGetValue(k.NextRecv, out byte[] body))
                    {
                        k.Early.Remove(k.NextRecv++);
                        if (body.Length > 0) k.Stream.Feed(body);
                    }
                    if (!k.Started && k.NextRecv > 0) { k.Started = true; new Thread(() => Negotiate(k)) { IsBackground = true, Name = "tls" }.Start(); }
                }
                Resend(k, Now);
            }
        }

        // ---- TLS, login and keys ----------------------------------------------------------------------------------------

        void Say(Key k, string text) { var b = Encoding.UTF8.GetBytes(text + "\0"); try { lock (k.Ssl) k.Ssl.Write(b, 0, b.Length); } catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is InvalidOperationException) { } }

        void Negotiate(Key k)
        {
            string refused = null;
            try
            {
                var ssl = new SslStream(k.Stream, false, (o, cert, chain, errors) => { refused = CheckServer(cert, chain); return refused == null; });
                var opt = new SslClientAuthenticationOptions { TargetHost = "", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, CertificateRevocationCheckMode = X509RevocationMode.NoCheck };
                if (cfg.ClientCert != null)
                {
                    opt.ClientCertificates = new X509CertificateCollection { cfg.ClientCert };
                    opt.LocalCertificateSelectionCallback = (o, host, local, remote, issuers) => cfg.ClientCert;
                }
                ssl.AuthenticateAsClientAsync(opt, CancellationToken.None).GetAwaiter().GetResult();
                k.Ssl = ssl;

                byte[] pre = Bytes.Random(48), c1 = Bytes.Random(32), c2 = Bytes.Random(32);
                var m = new MemoryStream();
                Put(m, new byte[] { 0, 0, 0, 0, 2 }); Put(m, pre); Put(m, c1); Put(m, c2);
                PutString(m, Options());
                if (cfg.NeedsLogin) { PutString(m, user); PutString(m, k.Id != 0 && token != null ? token : password); } else { Put(m, new byte[4]); }
                PutString(m, PeerInfo());
                lock (ssl) ssl.Write(m.GetBuffer(), 0, (int)m.Length);

                // The server's half. What may follow in the same read is a message of its own.
                var b = new byte[8192]; int got = 0;
                while (got < 71 || got < 71 + (b[69] << 8 | b[70]))
                {
                    int r = ssl.Read(b, got, b.Length - got);
                    if (r <= 0) throw new IOException("closed");
                    got += r;
                    if (got >= 11 && Encoding.ASCII.GetString(b, 0, 11) == "AUTH_FAILED") { Message(k, Encoding.UTF8.GetString(b, 0, got).TrimEnd('\0')); return; }
                }
                if (Bytes.U32(b, 0) != 0 || b[4] != 2) throw new SessionEnd(Fail.Unsupported, "The server uses a key method that is not supported");
                byte[] s1 = Bytes.Slice(b, 5, 32), s2 = Bytes.Slice(b, 37, 32);
                byte[] master = Prf.Tls1(pre, "OpenVPN master secret", 48, c1, s1);
                byte[] material = Prf.Tls1(master, "OpenVPN key expansion", 256, c2, s2, sid, serverSid);
                Array.Clear(pre, 0, pre.Length); Array.Clear(master, 0, master.Length);

                string tail = Encoding.UTF8.GetString(b, 71 + (b[69] << 8 | b[70]), got - 71 - (b[69] << 8 | b[70]));
                if (k.Id == 0)
                {
                    lock (gate) { k.Made = Now; }
                    firstKeys = material;
                    k.WantPush = true;
                }
                else { UseKeys(k, material); log("keys renewed"); }
                foreach (var word in new[] { "AUTH_FAILED", "PUSH_REPLY" }) { int i = tail.IndexOf(word, StringComparison.Ordinal); if (i >= 0) { Message(k, tail.Substring(i).Split('\0')[0]); break; } }

                var text = new StringBuilder();
                while (end == null)
                {
                    int r = ssl.Read(b, 0, b.Length);
                    if (r <= 0) break;
                    text.Append(Encoding.UTF8.GetString(b, 0, r));
                    string all = text.ToString(); int z;
                    while ((z = all.IndexOf('\0')) >= 0) { Message(k, all.Substring(0, z)); all = all.Substring(z + 1); }
                    text.Clear().Append(all);
                }
            }
            catch (SessionEnd e) { Over(e.Kind, e.Message); }
            catch (Exception e)
            {
                if (end != null || keys[k.Id] != k) return;
                if (refused != null) Over(Fail.Certificate, refused);
                else if (e is AuthenticationException) Over(Fail.Network, "The secure login failed: " + Innermost(e));
                else if (e is IOException || e is ObjectDisposedException) { if (k.Data == null) Over(Fail.Network, "The server ended the login"); }
                else Over(Fail.Network, "Unexpected: " + e.GetType().Name + ": " + Innermost(e));
            }
        }

        byte[] firstKeys;
        static string Innermost(Exception e) { while (e.InnerException != null) e = e.InnerException; return e.Message; }
        static void Put(Stream s, byte[] b) { s.Write(b, 0, b.Length); }
        static void PutString(Stream s, string text)
        {
            var b = Encoding.UTF8.GetBytes((text ?? "") + "\0");
            s.WriteByte((byte)(b.Length >> 8)); s.WriteByte((byte)b.Length); s.Write(b, 0, b.Length);
        }

        /// <summary>The options string an older server compares with its own, or reads the cipher from.</summary>
        string Options()
        {
            string c = cfg.Cipher ?? cfg.DataCiphers[0]; bool aead = Suites.Aead(c);
            var o = new StringBuilder("V4,dev-type tun,link-mtu ").Append(cfg.TunMtu + (aead ? 49 : 41 + Hashes.Size(cfg.Auth)) + (cfg.CompMentioned ? 1 : 0) + (tcp ? 2 : 0) - (aead ? 0 : 4));
            o.Append(",tun-mtu ").Append(cfg.TunMtu).Append(",proto ").Append(tcp ? "TCPv4_CLIENT" : "UDPv4");
            if (cfg.CompMentioned) o.Append(",comp-lzo");
            if (cfg.TlsAuth != null && cfg.KeyDirection >= 0) o.Append(",keydir ").Append(cfg.KeyDirection);
            o.Append(",cipher ").Append(c).Append(",auth ").Append(aead ? "[null-digest]" : cfg.Auth).Append(",keysize ").Append(Suites.KeyBytes(c) * 8);
            if (cfg.TlsAuth != null) o.Append(",tls-auth");
            return o.Append(",key-method 2,tls-client").ToString();
        }

        string PeerInfo()
        {
            return "IV_VER=2.5.0\nIV_PLAT=linux\nIV_PROTO=2\n" + (cfg.DataCiphers.Contains("AES-256-GCM") && cfg.DataCiphers.Contains("AES-128-GCM") ? "IV_NCP=2\n" : "") +
                "IV_CIPHERS=" + string.Join(":", cfg.DataCiphers) + "\nIV_LZO_STUB=1\nIV_COMP_STUB=1\nIV_COMP_STUBv2=1\nIV_TCPNL=1\nIV_GUI_VER=vetro-openvpn_1.0.2\n";
        }

        void UseKeys(Key k, byte[] material)
        {
            var d = DataKey.Create(cipher, cfg.Auth, material);
            Array.Clear(material, 0, material.Length);
            int id = push.PeerId;
            heads[k.Id] = id >= 0 ? new[] { (byte)(DataV2 << 3 | k.Id), (byte)(id >> 16), (byte)(id >> 8), (byte)id } : new[] { (byte)(DataV1 << 3 | k.Id) };
            k.Made = Now; k.UseFrom = Now + 5000;                                        // the server may still be finishing its side
            k.Data = d;
        }

        string partial = "";
        void Message(Key k, string m)
        {
            if (m.StartsWith("PUSH_REPLY", StringComparison.Ordinal))
            {
                if (push != null) return;
                m = m.Length > 10 ? m.Substring(11) : "";
                bool more = m.EndsWith("push-continuation 2", StringComparison.Ordinal);
                partial += "," + m;
                if (more) return;
                var p = Pushed.Parse(partial, cfg);
                cipher = p.Cipher ?? cfg.Cipher;
                if (cipher == null || !Suites.Known(cipher)) throw new SessionEnd(Fail.Unsupported, "The server chose the cipher " + (cipher ?? "of the file") + ", which is not supported");
                if (!Suites.Aead(cipher) && cfg.Auth == null) throw new SessionEnd(Fail.Unsupported, "No packet authentication");
                if (p.Framing.HasValue) framing = p.Framing.Value;
                pingEvery = p.Ping > 0 ? p.Ping : cfg.Ping > 0 ? cfg.Ping : 0;
                restartAfter = p.PingRestart >= 0 ? p.PingRestart : cfg.PingRestart >= 0 ? cfg.PingRestart : 120;
                if (p.AuthToken != null) token = p.AuthToken;
                push = p;
                UseKeys(k, firstKeys);
                onUp(p, cipher);
                lastRecv = lastSend = lastData = Now;
                current = k;
            }
            else if (m.StartsWith("AUTH_FAILED", StringComparison.Ordinal))
            {
                string why = m.Length > 12 ? m.Substring(12) : "";
                if (why.StartsWith("CRV1", StringComparison.Ordinal)) throw new SessionEnd(Fail.Login, "The server asks for a one-time code, which is not supported");
                if (why.StartsWith("TEMP", StringComparison.Ordinal)) throw new SessionEnd(Fail.Server, "The server is not taking logins right now");
                throw new SessionEnd(Fail.Login, "The server refused the user name or password" + (why.Length > 0 ? " (" + why + ")" : ""));
            }
            else if (m.StartsWith("RESTART", StringComparison.Ordinal)) throw new SessionEnd(Fail.Server, "The server is restarting");
            else if (m.StartsWith("HALT", StringComparison.Ordinal)) throw new SessionEnd(Fail.Server, "The server ended the connection" + (m.Length > 5 ? " (" + m.Substring(5) + ")" : ""));
            else if (m.StartsWith("EXIT", StringComparison.Ordinal)) throw new SessionEnd(Fail.Server, "The server ended the connection");
        }

        /// <summary>A certificate's subject in one spelling: .NET and OpenVPN name two of its fields differently.</summary>
        static string Subject(string s) { return ("," + s.Replace("\"", "").Replace(", ", ",")).Replace(",ST=", ",S=").Replace(",emailAddress=", ",E="); }

        // ---- the server's certificate -----------------------------------------------------------------------------------

        /// <summary>
        /// Null when the certificate is good. Only the file's own authority counts, never the TV's list: the chain must end in
        /// one of its certificates, byte for byte, with no fault but that this root is not in the TV's list.
        /// </summary>
        string CheckServer(X509Certificate certificate, X509Chain sent)
        {
            if (certificate == null) return "The server showed no certificate";
            var cert = new X509Certificate2(certificate);
            if (cfg.Fingerprints.Count > 0)
            {
                using (var h = SHA256.Create()) { var f = h.ComputeHash(cert.RawData); if (!cfg.Fingerprints.Any(x => x.SequenceEqual(f))) return "The server's certificate is not the one in the file"; }
                if (cfg.Ca.Count == 0) return null;
            }
            using (var chain = new X509Chain())
            {
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                foreach (var c in cfg.Ca) chain.ChainPolicy.ExtraStore.Add(c);
                if (sent != null) foreach (var c in sent.ChainPolicy.ExtraStore) chain.ChainPolicy.ExtraStore.Add(c);
                chain.Build(cert);
                var elements = chain.ChainElements.Cast<X509ChainElement>().ToList();
                foreach (var e in elements)
                    foreach (var s in e.ChainElementStatus)
                        if (s.Status == X509ChainStatusFlags.NotTimeValid) return "The server's certificate is out of date, or the TV's clock is wrong (" + DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC)";
                        else if (s.Status != X509ChainStatusFlags.UntrustedRoot && s.Status != X509ChainStatusFlags.NoError) return "The server's certificate was not issued by the file's authority (" + s.Status + ")";
                foreach (var s in chain.ChainStatus) if (s.Status != X509ChainStatusFlags.UntrustedRoot && s.Status != X509ChainStatusFlags.NoError) return "The server's certificate was not issued by the file's authority (" + s.Status + ")";
                if (elements.Count < 2 || !cfg.Ca.Any(c => c.RawData.SequenceEqual(elements[elements.Count - 1].Certificate.RawData))) return "The server's certificate was not issued by the file's authority";
            }
            if (cfg.RemoteCertTls)
            {
                var eku = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
                if (eku == null || !eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.1")) return "The certificate shown is not a server's (remote-cert-tls)";
            }
            if (cfg.VerifyName != null)
            {
                string cn = cert.GetNameInfo(X509NameType.SimpleName, false) ?? "";
                bool ok = cfg.VerifyType == "name" ? cn == cfg.VerifyName : cfg.VerifyType == "name-prefix" ? cn.StartsWith(cfg.VerifyName, StringComparison.Ordinal)
                    : Subject(cert.SubjectName.Decode(X500DistinguishedNameFlags.None)) == Subject(cfg.VerifyName) || Subject(cert.SubjectName.Decode(X500DistinguishedNameFlags.Reversed)) == Subject(cfg.VerifyName);
                if (!ok) return "The server is '" + cn + "', not the one the file names (" + cfg.VerifyName + ")";
            }
            return null;
        }
    }
}
