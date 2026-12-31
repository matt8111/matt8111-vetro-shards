using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

namespace VetroOvpn
{
    static class Program
    {
        public const string Version = "1.0.1";

        static int Main(string[] args)
        {
            try
            {
                switch (args.Length > 0 ? args[0] : "")
                {
                    case "check":
                        // Reads an .ovpn file from standard input and says what it is, or what is wrong with it.
                        try { Console.WriteLine(Config.Parse(Console.In.ReadToEnd()).Summary()); return 0; }
                        catch (UserError e) { Console.WriteLine(Json.Object("error", e.Message)); return 1; }
                    case "probe": return Probe();
                    case "up": return new Runner(args).Run();
                    case "toast": return Toast.Show(args);
                    default: Console.Error.WriteLine("vetro-ovpn " + Version + ": check | probe | up | toast"); return 2;
                }
            }
            catch (Exception e) { Console.Error.WriteLine("vetro-ovpn: " + e); return 1; }
        }

        /// <summary>Tries on this TV everything a connection needs, without connecting.</summary>
        static int Probe()
        {
            string error = null;
            try
            {
                // The first message of a TLS login, into nothing: it needs the TV's own TLS library.
                var hello = new MemoryStream(); string why = null;
                var none = new ControlStream(x => hello.Write(x, 0, x.Length), 1000); none.End();
                using (var ssl = new System.Net.Security.SslStream(none))
                    try { ssl.AuthenticateAsClient("vpn"); } catch (Exception e) { while (e.InnerException != null) e = e.InnerException; why = e.Message; }
                if (hello.Length < 50 || hello.GetBuffer()[0] != 0x16) throw new CryptographicException("the TLS library does not work" + (why == null ? "" : ": " + why));
                var keys = Bytes.Random(256);
                foreach (var c in new[] { "AES-256-GCM", "AES-128-CBC" })
                {
                    using (var a = DataKey.Create(c, "SHA1", keys))
                    using (var b = DataKey.Create(c, "SHA1", Bytes.Join(Bytes.Slice(keys, 128, 128), Bytes.Slice(keys, 0, 128))))
                    {
                        byte[] buf = new byte[400], o = new byte[500], back = new byte[500]; buf[DataKey.Head] = 42;
                        int n = a.Seal(buf, DataKey.Head, 100, new byte[] { 0x48, 0, 0, 1 }, o);
                        if (b.Open(o, n, 4, back) != 100 || back[0] != 42) throw new CryptographicException(c + " gives a wrong result");
                    }
                }
                error = Tun.Check();
            }
            catch (Exception e) { error = e.GetType().Name + ": " + e.Message; }
            Console.WriteLine(Json.Object("version", Version, "runtime", RuntimeInformation.FrameworkDescription, "arch", RuntimeInformation.ProcessArchitecture.ToString(), "error", error));
            return error == null ? 0 : 1;
        }
    }

    /// <summary>`up`: keeps one profile connected until the stop file appears. Routes, DNS and firewall are net.sh's.</summary>
    class Runner
    {
        public const string If = "ovpntun";
        readonly string dir, profile, name; readonly bool killSwitch, popups, homeDns; readonly int deadline;
        readonly string stopFile, statusFile, wasUp, run;
        Config cfg; Tun tun; volatile Session session; string layout; bool netUp, everUp; string server = "", cipher = "", address = "", state = "connecting", lastError = "";
        long since, rx, tx; volatile bool stopping; readonly object netGate = new object();
        readonly Stopwatch clock = Stopwatch.StartNew(); long logged;
        List<IPEndPoint> ends = new List<IPEndPoint>(); List<bool> tcps = new List<bool>();
        Thread main;
        readonly string shell = Environment.GetEnvironmentVariable("VETRO_OVPN_SH") ?? "/bin/sh";
        string netShCache, popupShCache;

        public Runner(string[] a)
        {
            string Opt(string k, string d) { int i = Array.IndexOf(a, k); return i >= 0 && i + 1 < a.Length ? a[i + 1] : d; }
            dir = Opt("--dir", "/opt/vetro-openvpn"); profile = Opt("--profile", null); name = Opt("--name", "");
            run = Opt("--run", "/dev/shm/vetro-openvpn.d"); wasUp = Path.Combine(run, "was-up");
            stopFile = Path.Combine(run, "stop"); statusFile = Path.Combine(run, "status");
            killSwitch = a.Contains("--killswitch"); popups = !a.Contains("--no-popups"); homeDns = a.Contains("--home-dns");
            deadline = int.Parse(Opt("--deadline", "0"), CultureInfo.InvariantCulture);
            if (profile == null) throw new ArgumentException("--profile is missing");
        }

        void Log(string s)
        {
            if (logged > 256 * 1024) return;
            string l = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + s;
            logged += l.Length + 1;
            lock (clock) { Console.WriteLine(l); Console.Out.Flush(); }
        }

        bool Stop() { if (!stopping && File.Exists(stopFile)) stopping = true; return stopping; }

        void Status()
        {
            var s = session;
            string text = Json.Object("state", state, "profile", name, "server", server, "address", address, "cipher", cipher, "since", since, "rx", rx + (s == null ? 0 : s.Received), "tx", tx + (s == null ? 0 : s.Sent), "error", lastError);
            try { string t = statusFile + ".new"; File.WriteAllText(t, text + "\n"); File.Move(t, statusFile, true); } catch (IOException) { }
        }

        void Set(string st) { state = st; Status(); }

        /// <summary>net.sh up | down | ok, with what it needs in its environment.</summary>
        int NetScript(string verb, params string[] env)
        {
            // The TV refuses an unsigned script by path, so net.sh is fed to the shell on standard input.
            var i = new ProcessStartInfo(shell) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            i.ArgumentList.Add("-s"); i.ArgumentList.Add(verb);
            i.Environment["IF"] = If;
            for (int k = 0; k < env.Length; k += 2) i.Environment[env[k]] = env[k + 1];
            using (var p = Process.Start(i))
            {
                p.StandardInput.Write(netShCache ?? (netShCache = File.ReadAllText(Path.Combine(dir, "net.sh")))); p.StandardInput.Close();
                var err = p.StandardError.ReadToEndAsync(); string o = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
                if (o.Length > 0) foreach (var l in o.Split('\n')) Log("net: " + l);
                if (p.ExitCode != 0 && verb == "up") Log("net: " + err.Result.Trim());
                return p.ExitCode;
            }
        }

        public int Run()
        {
            main = Thread.CurrentThread;
            File.WriteAllText(Path.Combine(run, "program-pid"), Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture));
            // SIGTERM: stop like the stop file does, and give the clean-up a moment.
            AppDomain.CurrentDomain.ProcessExit += (s, e) => { if (Thread.CurrentThread != main && main.IsAlive && !stopping) { stopping = true; main.Join(4000); } };
            try { return Connect(); }
            catch (UserError e) { lastError = e.Message; Log(e.Message); Set("failed"); return 1; }
            finally
            {
                var t = tun; tun = null;
                if (t != null) t.Dispose();
                NetScript("down");
            }
        }

        int Connect()
        {
            cfg = Config.Parse(File.ReadAllText(profile + ".ovpn"));
            string user = cfg.InlineUser, password = cfg.InlinePassword;
            if (cfg.NeedsLogin && File.Exists(profile + ".auth"))
            {
                var l = File.ReadAllText(profile + ".auth").Split('\n');
                if (l.Length > 1 && l[0].Length > 0) { user = l[0]; password = l[1]; }
            }
            if (cfg.NeedsLogin && user == null) throw new UserError("This profile needs a user name and password: save it again with them");
            NetScript("down");                                                          // a crashed run's rules would block the lookup below
            Status();
            Log("vetro-ovpn " + Program.Version + " on " + RuntimeInformation.FrameworkDescription + ", profile " + name + (killSwitch ? ", kill switch" : ""));

            for (int i = 0; !Resolve(); i++)
            {
                lastError = "The server's name could not be looked up: is the TV online?";
                if (i == 0) Log(lastError);
                Status();
                if (Wait(3000)) return Leave();
                if (Expired()) return Quit(lastError, 1);
            }
            int next = cfg.RemoteRandom ? new Random().Next(ends.Count) : 0, failures = 0;
            long downSince = clock.ElapsedMilliseconds, lookedUp = 0; bool announced = false;
            while (true)
            {
                var to = ends[next % ends.Count]; bool tcp = tcps[next % ends.Count];
                Log("connecting to " + to + (tcp ? " (TCP)" : " (UDP)"));
                bool up = false; SessionEnd why;
                try
                {
                    using (var s = new Session(cfg, user, password, new Transport(to, tcp, 8000), tcp, (p, c) =>
                    {
                        Raise(p, c, to);
                        up = true; everUp = true; failures = 0; lastError = "";
                        since = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); Set("up");
                        Log("connected: " + server + ", " + c + ", address " + address);
                        announced = false;
                        try { File.WriteAllText(wasUp, ""); } catch (IOException) { }
                        Popup("ok", "VPN connected again", name + " \u00b7 " + server);            // shown only after a disconnection was
                    }, (b, n) => { var t = tun; if (t != null) t.Write(b, 0, n); }, Log))
                    {
                        long nextStatus = 0, nextCheck = 30000;
                        session = s;
                        why = s.Run(() =>
                        {
                            long now = clock.ElapsedMilliseconds;
                            if (now >= nextStatus) { nextStatus = now + 5000; Status(); }
                            if (up && now >= nextCheck) { nextCheck = now + 30000; lock (netGate) if (netUp && NetScript("ok") != 0) { Log("the routes were gone (a network change?): setting them again"); NetScript("up", netEnv); } }
                            if (!up) Dropped(downSince, ref announced);
                            Deliver();
                            return Stop() || !everUp && Expired();
                        });
                        session = null; rx += s.Received; tx += s.Sent;
                    }
                }
                catch (SocketException e) { why = new SessionEnd(Fail.Network, e.SocketErrorCode == SocketError.NetworkUnreachable ? "The TV is not online" : "The server cannot be reached: " + e.Message); }
                if (stopping) return Leave();
                if (!everUp && Expired()) return Quit(why.Kind == Fail.Stopped ? "Not connected after " + deadline + " seconds" + (lastError.Length > 0 ? ": " + lastError : "") : why.Message, 1);
                if (up) { downSince = clock.ElapsedMilliseconds; next--; }
                lastError = why.Message; since = 0;
                Log((up ? "disconnected: " : "not connected: ") + why.Message);
                if (why.Kind == Fail.Login || why.Kind == Fail.Certificate || why.Kind == Fail.Unsupported) return Quit(why.Message, why.Kind == Fail.Login ? 4 : 5);
                if (clock.ElapsedMilliseconds - lookedUp > 15 * 60000 && clock.ElapsedMilliseconds - downSince > 15 * 60000)
                {
                    // The server may have moved. Without the kill switch, start over; with it, stay blocked and only ask again
                    // where it is, which takes the TV's own DNS server back for a moment.
                    if (!killSwitch || !netUp) return Quit("No connection for 15 minutes: " + why.Message, 3);
                    lookedUp = clock.ElapsedMilliseconds;
                    lock (netGate)
                    {
                        NetScript("dnsoff");
                        var e0 = ends; var t0 = tcps; ends = new List<IPEndPoint>(); tcps = new List<bool>();
                        if (!Resolve()) { ends = e0; tcps = t0; }
                        netEnv[netEnv.Length - 1] = Servers();
                        NetScript("up", netEnv); layout = null;
                    }
                }
                Set(everUp ? "reconnecting" : "connecting");
                next++; failures++;
                int pause = up ? 500 : Math.Min(1000 * failures, 15000);
                for (long until = clock.ElapsedMilliseconds + pause; clock.ElapsedMilliseconds < until;)
                {
                    Dropped(downSince, ref announced); Deliver();
                    if (Wait(200)) return Leave();
                }
            }
        }

        bool Expired() { return deadline > 0 && clock.ElapsedMilliseconds > deadline * 1000L; }
        bool Wait(int ms) { for (int t = 0; t < ms && !Stop(); t += 100) Thread.Sleep(100); return stopping; }
        int Leave() { Log("stopped"); state = "off"; since = 0; Status(); return 0; }
        int Quit(string why, int code) { lastError = why; Log("giving up: " + why); since = 0; Set("failed"); return code; }

        bool Resolve()
        {
            ends.Clear(); tcps.Clear();
            foreach (var r in cfg.Remotes.Take(16))
            {
                try
                {
                    var ips = Net.IsV4(r.Host) ? new[] { IPAddress.Parse(r.Host) } : Dns.GetHostAddresses(r.Host).Where(x => x.AddressFamily == AddressFamily.InterNetwork).Take(4).ToArray();
                    foreach (var ip in ips) if (ends.Count < 16) { ends.Add(new IPEndPoint(ip, r.Port)); tcps.Add(r.Tcp); }
                }
                catch (SocketException) { }
            }
            return ends.Count > 0;
        }

        /// <summary>
        /// Ten seconds without the VPN: say so on the TV, once. Without the kill switch the TV also gets its normal internet back
        /// until the VPN returns; with it, everything but the home network stays blocked.
        /// </summary>
        void Dropped(long downSince, ref bool announced)
        {
            if (!everUp || announced || clock.ElapsedMilliseconds - downSince < 10000) return;
            announced = true;
            if (!killSwitch) lock (netGate) { NetScript("down"); netUp = false; layout = null; var t = tun; tun = null; if (t != null) t.Dispose(); Log("the TV uses its normal connection until the VPN is back"); }
            Popup("off", "VPN disconnected", killSwitch ? "Internet is blocked until it reconnects" : "The TV is on its normal connection. Reconnecting\u2026");
        }

        // ---- popups: held back while the picture is off, and only the newest is kept -------------------------------------

        string[] popup; long popupAt;
        void Popup(string kind, string title, string text) { if (popups) { popup = new[] { kind, title, text }; popupAt = 0; } }
        void Deliver()
        {
            if (popup == null || clock.ElapsedMilliseconds < popupAt) return;
            popupAt = clock.ElapsedMilliseconds + 15000;
            var i = new ProcessStartInfo(shell) { UseShellExecute = false, RedirectStandardInput = true };
            i.ArgumentList.Add("-s"); foreach (var x in popup) i.ArgumentList.Add(x);
            i.Environment["DIR"] = dir; i.Environment["RUN"] = run;
            try { using (var p = Process.Start(i)) { p.StandardInput.Write(popupShCache ?? (popupShCache = File.ReadAllText(Path.Combine(dir, "popup.sh")))); p.StandardInput.Close(); if (p.WaitForExit(10000) && p.ExitCode != 10) { if (p.ExitCode != 0) Log("the popup could not be shown"); popup = null; } } }   // 10: the picture is off
            catch (Exception e) { Log("popup: " + e.Message); popup = null; }
        }

        // ---- the interface ----------------------------------------------------------------------------------------------

        string[] netEnv;

        void Raise(Pushed p, string c, IPEndPoint to)
        {
            cipher = c; server = to.Address + ":" + to.Port; address = p.Address;
            bool full = p.Redirect || cfg.RedirectGateway;
            var dns = p.Dns.Concat(cfg.Dns).Distinct().ToList();
            if (full && dns.Count == 0) dns.Add("9.9.9.9");
            if (homeDns) dns.Clear();                                                     // the TV keeps asking the server it has, on the home network
            var routes = p.Routes.Concat(cfg.Routes).Distinct().ToList();
            // Room for this client's own packets in a 1492-byte link; larger ones from the server are still accepted.
            int overhead = Suites.Aead(c) ? 28 + 24 + 1 : 28 + 4 + Hashes.Size(cfg.Auth) + 16 + 16 + 5;
            int mtu = Math.Min(Math.Min(1400, 1492 - overhead), Math.Min(cfg.TunMtu, p.TunMtu > 0 ? p.TunMtu : 1500));
            string now = p.Layout() + mtu;
            lock (netGate)
            {
                if (netUp && now == layout) return;
                if (tun == null)
                {
                    tun = new Tun(If);
                    var mine = tun;
                    new Thread(() => FromTv(mine)) { IsBackground = true, Name = "tun" }.Start();
                }
                netEnv = new[] { "ADDR", p.Address + "/" + p.Prefix, "PEER", p.Peer ?? "", "MTU", mtu.ToString(CultureInfo.InvariantCulture), "FULL", full ? "1" : "0", "ROUTES", string.Join(" ", routes),
                    "DNS", dns.Count > 0 ? dns[0] : "", "KS", killSwitch && full ? "1" : "0",
                    "SERVERS", Servers() };
                if (killSwitch && !full) Log("kill switch not used: the server only offers its own network, not the internet");
                if (NetScript("up", netEnv) != 0) throw new SessionEnd(Fail.Unsupported, "The TV refused the routes for the tunnel (see the log)");
                netUp = true; layout = now;
            }
        }

        string Servers() { return string.Join(" ", ends.Select((e, i) => e.Address + ":" + e.Port + ":" + (tcps[i] ? "tcp" : "udp")).Distinct()); }

        /// <summary>Packets the TV sends into the tunnel.</summary>
        void FromTv(Tun t)
        {
            var b = new byte[DataKey.Head + 2048 + 64];
            while (tun == t)
            {
                int n;
                try { n = t.Read(b, DataKey.Head, 2048, 500); } catch (Exception) { return; }
                if (n < 0) return;
                if (n == 0 || b[DataKey.Head] >> 4 != 4) continue;
                var s = session;
                if (s == null) continue;
                try { s.Send(b, DataKey.Head, n); s.Sent += n; } catch (Exception e) when (e is SocketException || e is ObjectDisposedException || e is NullReferenceException) { }
            }
        }
    }
}
