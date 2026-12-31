using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace VetroOvpn
{
    /// <summary>
    /// Turns a server name into IPv4 addresses with its own DNS queries, because the TV's system resolver
    /// (Dns.GetHostAddresses) does not work on Tizen — it has no usable resolver configuration, so a host-name server in a
    /// .ovpn file could never be reached. We ask, in order: a server named for a test, the TV's own resolv.conf, the default
    /// gateway (home routers usually answer DNS), then public resolvers. Only A records; this runs before the tunnel, so plain
    /// UDP to port 53 is fine. Any system resolver that does happen to work is tried last.
    /// </summary>
    static class Resolver
    {
        public static List<IPAddress> Resolve(string host, Action<string> log)
        {
            var found = new List<IPAddress>();
            if (IPAddress.TryParse(host, out var literal)) { if (literal.AddressFamily == AddressFamily.InterNetwork) found.Add(literal); return found; }
            var tried = new List<string>();
            foreach (var ns in Servers())
            {
                tried.Add(ns.ToString());
                try
                {
                    var a = QueryA(host, ns);
                    if (a.Count > 0) { log("resolved " + host + " to " + string.Join(", ", a) + " via " + ns); return a; }
                }
                catch (Exception) { /* next server */ }
            }
            try { foreach (var a in Dns.GetHostAddresses(host)) if (a.AddressFamily == AddressFamily.InterNetwork) found.Add(a); } catch (Exception) { }
            if (found.Count == 0) log("could not resolve " + host + " (tried " + string.Join(", ", tried) + " and the system resolver)");
            return found;
        }

        static IEnumerable<IPAddress> Servers()
        {
            var seen = new HashSet<string>();
            foreach (var s in TestOverride().Concat(ResolvConf()).Concat(Gateways()).Concat(new[] { "9.9.9.9", "149.112.112.112", "1.1.1.1", "8.8.8.8" }))
                if (IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && seen.Add(ip.ToString())) yield return ip;
        }

        static IEnumerable<string> TestOverride()
        {
            var v = Environment.GetEnvironmentVariable("VETRO_OVPN_DNS");
            return string.IsNullOrEmpty(v) ? Enumerable.Empty<string>() : v.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        }

        static IEnumerable<string> ResolvConf()
        {
            var r = new List<string>();
            try { foreach (var l in File.ReadAllLines("/etc/resolv.conf")) { var t = l.Trim(); if (t.StartsWith("nameserver", StringComparison.Ordinal)) { var p = t.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries); if (p.Length > 1) r.Add(p[1]); } } }
            catch (Exception) { }
            return r;
        }

        /// <summary>The default gateway(s) from /proc/net/route; a home router usually answers DNS even when the TV has no resolver set.</summary>
        static IEnumerable<string> Gateways()
        {
            var r = new List<string>();
            try
            {
                foreach (var l in File.ReadAllLines("/proc/net/route").Skip(1))
                {
                    var f = l.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length > 3 && f[1] == "00000000" && f[2].Length == 8 && uint.TryParse(f[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint g) && g != 0)
                    {
                        var b = BitConverter.GetBytes(g);                 // the field is little-endian on the little-endian TV
                        if (!BitConverter.IsLittleEndian) Array.Reverse(b);
                        r.Add(b[0] + "." + b[1] + "." + b[2] + "." + b[3]);
                    }
                }
            }
            catch (Exception) { }
            return r;
        }

        static List<IPAddress> QueryA(string host, IPAddress server)
        {
            ushort id = (ushort)new Random().Next(1, 65536);
            byte[] q = Build(host, id);
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.ReceiveTimeout = 3000;
                s.Connect(new IPEndPoint(server, 53));
                s.Send(q);
                var buf = new byte[1500];
                int n = s.Receive(buf);
                return Parse(buf, n, id);
            }
        }

        static byte[] Build(string host, ushort id)
        {
            var m = new MemoryStream();
            void U16(int v) { m.WriteByte((byte)(v >> 8)); m.WriteByte((byte)v); }
            U16(id); U16(0x0100); U16(1); U16(0); U16(0); U16(0);         // RD set; one question
            foreach (var label in host.Split('.'))
            {
                var lb = Encoding.ASCII.GetBytes(label);
                if (lb.Length == 0 || lb.Length > 63) continue;
                m.WriteByte((byte)lb.Length); m.Write(lb, 0, lb.Length);
            }
            m.WriteByte(0); U16(1); U16(1);                              // A, IN
            return m.ToArray();
        }

        static int SkipName(byte[] b, int pos)
        {
            while (pos < b.Length)
            {
                int len = b[pos];
                if (len == 0) return pos + 1;
                if ((len & 0xC0) == 0xC0) return pos + 2;                // a compression pointer ends the name
                pos += 1 + len;
            }
            return pos;
        }

        static List<IPAddress> Parse(byte[] b, int n, ushort id)
        {
            var outp = new List<IPAddress>();
            if (n < 12 || (b[0] << 8 | b[1]) != id || (b[3] & 0x0F) != 0) return outp;   // our id, no error
            int qd = b[4] << 8 | b[5], an = b[6] << 8 | b[7], pos = 12;
            for (int i = 0; i < qd; i++) { pos = SkipName(b, pos); pos += 4; }
            for (int i = 0; i < an && pos + 10 <= n; i++)
            {
                pos = SkipName(b, pos);
                if (pos + 10 > n) break;
                int type = b[pos] << 8 | b[pos + 1], cls = b[pos + 2] << 8 | b[pos + 3], rdlen = b[pos + 8] << 8 | b[pos + 9];
                pos += 10;
                if (type == 1 && cls == 1 && rdlen == 4 && pos + 4 <= n) outp.Add(new IPAddress(new[] { b[pos], b[pos + 1], b[pos + 2], b[pos + 3] }));
                pos += rdlen;
            }
            return outp;
        }
    }
}
