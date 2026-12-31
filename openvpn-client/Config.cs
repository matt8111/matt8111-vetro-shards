using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace VetroOvpn
{
    /// <summary>A problem the person can act on; its text is shown as it is.</summary>
    class UserError : Exception { public UserError(string m) : base(m) { } }

    class Remote { public string Host; public int Port; public bool Tcp; }

    /// <summary>How each data packet is framed when the config or the server mentions compression. Nothing is ever compressed.</summary>
    enum Framing { None, Prefix, Swap, V2 }

    /// <summary>An .ovpn client file. Only what this client does is kept; what it cannot do is refused by name. Scripts are never run.</summary>
    class Config
    {
        public readonly List<Remote> Remotes = new List<Remote>();
        public bool RemoteRandom;
        public string Cipher;                      // --cipher, for servers that do not negotiate; null: none this client knows
        public readonly List<string> DataCiphers = new List<string>();
        public string Auth = "SHA1";
        public Framing Framing = Framing.None;
        public bool CompMentioned;
        public readonly List<X509Certificate2> Ca = new List<X509Certificate2>();
        public X509Certificate2 ClientCert;
        public readonly List<byte[]> Fingerprints = new List<byte[]>();
        public byte[] TlsAuth, TlsCrypt, WrappedKey;   // static keys (256 bytes); WrappedKey: the server's part of tls-crypt-v2
        public int KeyDirection = -1;
        public bool RemoteCertTls;
        public string VerifyName, VerifyType;
        public bool NeedsLogin;
        public string InlineUser, InlinePassword;
        public int Ping, PingRestart = -1, RenegSec = 3600, HandWindow = 60, TunMtu = 1500;
        public bool RedirectGateway, RouteNoPull;
        public readonly List<string> Routes = new List<string>();
        public readonly List<string> Dns = new List<string>();
        public readonly List<KeyValuePair<string, string>> PullFilters = new List<KeyValuePair<string, string>>();
        public readonly List<string> Warnings = new List<string>();

        static readonly string[] InlineTags = { "ca", "cert", "key", "tls-auth", "tls-crypt", "tls-crypt-v2", "auth-user-pass", "connection",
            "crl-verify", "dh", "extra-certs", "pkcs12", "secret", "http-proxy-user-pass", "peer-fingerprint", "verify-hash" };

        public static Config Parse(string text)
        {
            var c = new Config();
            var inline = new Dictionary<string, string>();
            var files = new Dictionary<string, string>();
            var connections = new List<string>();
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\uFEFF').Split('\n');
            var top = new List<string[]>();
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length > 2 && line[0] == '<' && line[line.Length - 1] == '>' && line[1] != '/')
                {
                    string tag = line.Substring(1, line.Length - 2).Trim();
                    var body = new StringBuilder();
                    int j = i + 1;
                    for (; j < lines.Length && lines[j].Trim() != "</" + tag + ">"; j++) body.Append(lines[j]).Append('\n');
                    if (j >= lines.Length) throw new UserError("The file is cut off: <" + tag + "> has no </" + tag + ">");
                    if (tag == "connection") connections.Add(body.ToString()); else inline[tag] = body.ToString();
                    i = j;
                    continue;
                }
                var w = Words(line);
                if (w.Length == 0) continue;
                if (w[0].StartsWith("--", StringComparison.Ordinal)) w[0] = w[0].Substring(2);
                if (w[0] == "setenv" && w.Length > 2 && w[1] == "opt") w = w.Skip(2).ToArray();
                top.Add(w);
            }

            bool client = false, tlsClient = false, pull = false, tcp = false;
            int port = 1194;
            var remotes = new List<string[]>();
            foreach (var w in top)
            {
                string a = w.Length > 1 ? w[1] : null;
                switch (w[0])
                {
                    case "client": client = true; break;
                    case "tls-client": tlsClient = true; break;
                    case "pull": pull = true; break;
                    case "dev":
                    case "dev-type":
                        if (a != null && a.StartsWith("tap", StringComparison.Ordinal)) throw new UserError("This file uses a bridged connection (dev tap). Only routed ones (dev tun) work here.");
                        break;
                    case "proto": tcp = IsTcp(a, c); break;
                    case "port": case "rport": port = Port(a); break;
                    case "remote": if (a == null) throw new UserError("The file has a remote line without an address"); remotes.Add(w); break;
                    case "remote-random": c.RemoteRandom = true; break;
                    case "cipher": c.Cipher = (a ?? "").ToUpperInvariant(); break;
                    case "data-ciphers-fallback": c.Cipher = (a ?? "").ToUpperInvariant(); break;
                    case "data-ciphers": case "ncp-ciphers":
                        foreach (var n in (a ?? "").ToUpperInvariant().Split(':')) { string k = n.TrimStart('?'); if (Suites.Known(k) && !c.DataCiphers.Contains(k)) c.DataCiphers.Add(k); }
                        break;
                    case "auth": c.Auth = Hashes.Canonical(a); if (c.Auth == null) throw new UserError("auth " + a + " is not supported (SHA1, SHA256, SHA384 or SHA512)"); break;
                    case "compress": case "comp-lzo": c.Framing = FramingOf(w[0], a); c.CompMentioned = c.Framing != Framing.None; break;
                    case "key-direction": c.KeyDirection = Direction(a); break;
                    case "remote-cert-tls": if (a == "server") c.RemoteCertTls = true; break;
                    case "remote-cert-eku": if (a == "TLS Web Server Authentication" || a == "1.3.6.1.5.5.7.3.1") c.RemoteCertTls = true; break;
                    case "ns-cert-type": if (a == "server") c.RemoteCertTls = true; break;
                    case "verify-x509-name": c.VerifyName = a; c.VerifyType = w.Length > 2 ? w[2] : "subject"; break;
                    case "auth-user-pass": c.NeedsLogin = true; break;
                    case "ping": c.Ping = Int(a, 0, 3600, w[0]); break;
                    case "ping-restart": c.PingRestart = Int(a, 0, 86400, w[0]); break;
                    case "keepalive": c.Ping = Int(a, 0, 3600, w[0]); c.PingRestart = Int(w.Length > 2 ? w[2] : null, 0, 86400, w[0]); break;
                    case "reneg-sec": c.RenegSec = Int(a, 0, int.MaxValue, w[0]); break;
                    case "hand-window": c.HandWindow = Int(a, 5, 600, w[0]); break;
                    case "tun-mtu": c.TunMtu = Int(a, 576, 65535, w[0]); break;
                    case "redirect-gateway": c.RedirectGateway = true; break;
                    case "route-nopull": c.RouteNoPull = true; break;
                    case "route": { string r = Net.Cidr(a, w.Length > 2 ? w[2] : null); if (r != null) c.Routes.Add(r); else c.Warnings.Add("route " + a + " skipped: only plain addresses work"); break; }
                    case "dhcp-option": if (a == "DNS" && w.Length > 2 && Net.IsV4(w[2])) c.Dns.Add(w[2]); break;
                    case "pull-filter": if (w.Length > 2) c.PullFilters.Add(new KeyValuePair<string, string>(a, w[2])); break;
                    case "peer-fingerprint": if (a != null) c.AddFingerprint(a); break;
                    case "ca": case "cert": case "key": case "tls-crypt": case "tls-crypt-v2": case "tls-auth": case "pkcs12": case "secret":
                        if (w[0] == "tls-auth" && w.Length > 2) c.KeyDirection = Direction(w[2]);
                        if (a != null && a != "[inline]") files[w[0]] = a;
                        break;
                    case "fragment": if (a != "0") throw new UserError("This file uses 'fragment', which is not supported"); break;
                    case "http-proxy": case "socks-proxy": throw new UserError("This file connects through a proxy (" + w[0] + "), which is not supported"); 
                    case "scramble": throw new UserError("This file uses 'scramble' (a patched OpenVPN), which is not supported");
                    case "static-challenge": throw new UserError("This server asks for a one-time code at each login (static-challenge), which is not supported");
                    case "up": case "down": case "route-up": case "route-pre-down": case "ipchange": case "plugin": case "tls-verify": case "auth-user-pass-verify":
                        c.Warn("Scripts named in the file (" + w[0] + ") are never run"); break;
                }
            }

            foreach (var t in new[] { "ca", "cert", "key", "tls-auth", "tls-crypt", "tls-crypt-v2" })
                if (files.ContainsKey(t) && !inline.ContainsKey(t))
                    throw new UserError("The file points to another file (" + t + " " + files[t] + "). Paste that file's text into this one between <" + t + "> and </" + t + ">, and remove the '" + t + "' line.");
            if (inline.ContainsKey("secret") || files.ContainsKey("secret")) throw new UserError("This file uses a static key (secret) instead of certificates, which is not supported");
            if (inline.ContainsKey("pkcs12") || files.ContainsKey("pkcs12")) throw new UserError("This file uses a PKCS#12 bundle, which is not supported: use one with <ca>, <cert> and <key>");
            if (!client && !(tlsClient && pull))
            {
                if (text.IndexOf("[Interface]", StringComparison.OrdinalIgnoreCase) >= 0) throw new UserError("This is a WireGuard file. Use the VPN Shard for it: this one is for OpenVPN (.ovpn) files.");
                throw new UserError("This is not an OpenVPN client file: it has no 'client' line");
            }

            // Servers: <connection> blocks first, then plain remote lines.
            foreach (var body in connections)
            {
                bool ctcp = tcp; int cport = port; string[] cr = null;
                foreach (var l in body.Split('\n'))
                {
                    var w = Words(l.Trim());
                    if (w.Length < 2) continue;
                    if (w[0] == "remote") cr = w; else if (w[0] == "proto") ctcp = IsTcp(w[1], c); else if (w[0] == "port" || w[0] == "rport") cport = Port(w[1]);
                }
                if (cr != null) c.AddRemote(cr, cport, ctcp);
            }
            foreach (var w in remotes) c.AddRemote(w, port, tcp);
            if (c.Remotes.Count == 0) throw new UserError("The file has no server: a 'remote' line is missing");

            if (inline.TryGetValue("ca", out string ca)) foreach (var der in Pem.Blocks(ca, "CERTIFICATE")) c.Ca.Add(Pem.Cert(der, "ca"));
            if (inline.TryGetValue("peer-fingerprint", out string fp)) foreach (var l in fp.Split('\n')) if (l.Trim().Length > 0) c.AddFingerprint(l.Trim());
            if (c.Ca.Count == 0 && c.Fingerprints.Count == 0) throw new UserError("The file has no <ca> certificate, so the server could not be checked");
            if (inline.TryGetValue("tls-auth", out string ta)) c.TlsAuth = Pem.StaticKey(ta, "tls-auth");
            if (inline.TryGetValue("tls-crypt", out string tc)) c.TlsCrypt = Pem.StaticKey(tc, "tls-crypt");
            if (inline.TryGetValue("tls-crypt-v2", out string t2))
            {
                byte[] all = Pem.Blocks(t2, "OpenVPN tls-crypt-v2 client key").FirstOrDefault();
                if (all == null || all.Length < 256 + 32 + 2) throw new UserError("The <tls-crypt-v2> key is damaged");
                c.TlsCrypt = all.Take(256).ToArray();
                c.WrappedKey = all.Skip(256).ToArray();
            }
            if (inline.ContainsKey("cert") != inline.ContainsKey("key")) throw new UserError("The file has only one of <cert> and <key>: both are needed");
            if (inline.TryGetValue("cert", out string cert)) c.ClientCert = Pem.CertWithKey(cert, inline["key"]);
            if (inline.TryGetValue("auth-user-pass", out string up))
            {
                var l = up.Split('\n');
                c.NeedsLogin = true;
                if (l.Length > 1 && l[0].Trim().Length > 0) { c.InlineUser = l[0].Trim(); c.InlinePassword = l[1].TrimEnd('\r'); }
            }
            if (c.ClientCert == null && !c.NeedsLogin) throw new UserError("The file has neither a login (auth-user-pass) nor a client certificate (<cert> and <key>)");

            if (inline.ContainsKey("crl-verify")) c.Warn("The list of revoked servers in the file (crl-verify) is not used");
            if (!c.RemoteCertTls && c.VerifyName == null && c.Fingerprints.Count == 0) c.Warn("The file does not say how to recognise the server (no remote-cert-tls or verify-x509-name), so any certificate from the same authority is accepted");
            if (c.Cipher != null && !Suites.Known(c.Cipher)) { if (c.Cipher.Length > 0) c.Warn("Cipher " + c.Cipher + " is not supported: this works only if the server also offers AES"); c.Cipher = null; }
            foreach (var d in new[] { "AES-256-GCM", "AES-128-GCM" }) if (!c.DataCiphers.Contains(d) && !top.Any(w => w[0] == "data-ciphers")) c.DataCiphers.Add(d);
            if (c.Cipher != null && !c.DataCiphers.Contains(c.Cipher)) c.DataCiphers.Add(c.Cipher);
            if (c.DataCiphers.Count == 0) throw new UserError("None of the file's ciphers is supported (AES-GCM or AES-CBC)");
            return c;
        }

        void Warn(string s) { if (!Warnings.Contains(s)) Warnings.Add(s); }

        void AddRemote(string[] w, int port, bool tcp)
        {
            string host = w[1];
            if (host.IndexOf(':') >= 0) { Warn("Server " + host + " skipped: only IPv4 works"); return; }
            if (host.Length > 253 || host.Any(ch => !(ch < 128 && (char.IsLetterOrDigit(ch) || ch == '.' || ch == '-' || ch == '_')))) throw new UserError("The server address '" + host + "' is not valid");
            Remotes.Add(new Remote { Host = host, Port = w.Length > 2 ? Port(w[2]) : port, Tcp = w.Length > 3 ? IsTcp(w[3], this) : tcp });
        }

        void AddFingerprint(string s)
        {
            var hex = s.Replace(":", "").Trim();
            if (hex.Length != 64 || !Hex.Try(hex, out byte[] b)) throw new UserError("A peer-fingerprint in the file is not a SHA-256 fingerprint");
            Fingerprints.Add(b);
        }

        static bool IsTcp(string p, Config c)
        {
            switch ((p ?? "").ToLowerInvariant())
            {
                case "udp": case "udp4": return false;
                case "tcp": case "tcp4": case "tcp-client": case "tcp4-client": return true;
                case "udp6": c.Warn("The file asks for IPv6; IPv4 is used"); return false;
                case "tcp6": case "tcp6-client": c.Warn("The file asks for IPv6; IPv4 is used"); return true;
                default: throw new UserError("proto " + p + " is not supported (udp or tcp)");
            }
        }

        static int Port(string s) { return Int(s, 1, 65535, "port"); }

        static int Int(string s, int lo, int hi, string what)
        {
            if (int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int v) && v >= lo && v <= hi) return v;
            throw new UserError("'" + what + " " + s + "' in the file is not valid");
        }

        static int Direction(string s) { if (s == "0") return 0; if (s == "1") return 1; throw new UserError("key-direction must be 0 or 1"); }

        public static Framing FramingOf(string option, string arg)
        {
            if (option == "comp-lzo") return Framing.Prefix;
            switch (arg)
            {
                case "lzo": return Framing.Prefix;
                case "stub-v2": case "lz4-v2": return Framing.V2;
                case "migrate": return Framing.None;
                default: return Framing.Swap;            // compress, compress stub, compress lz4
            }
        }

        /// <summary>One line as OpenVPN reads it: words, "quotes", 'quotes', \ escapes, # and ; comments.</summary>
        public static string[] Words(string line)
        {
            var words = new List<string>();
            var cur = new StringBuilder();
            bool any = false; char quote = '\0';
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (quote != '\0')
                {
                    if (ch == quote) quote = '\0';
                    else if (ch == '\\' && quote == '"' && i + 1 < line.Length) cur.Append(line[++i]);
                    else cur.Append(ch);
                }
                else if (char.IsWhiteSpace(ch)) { if (any) { words.Add(cur.ToString()); cur.Clear(); any = false; } }
                else if ((ch == '#' || ch == ';') && !any) break;
                else if (ch == '"' || ch == '\'') { quote = ch; any = true; }
                else if (ch == '\\' && i + 1 < line.Length) { cur.Append(line[++i]); any = true; }
                else { cur.Append(ch); any = true; }
            }
            if (any) words.Add(cur.ToString());
            return words.ToArray();
        }

        /// <summary>What the dashboard shows of a profile: never a key or a login.</summary>
        public string Summary()
        {
            var r = Remotes[0];
            return Json.Object("server", r.Host, "port", r.Port, "proto", r.Tcp ? "TCP" : "UDP", "servers", Remotes.Count,
                "cipher", Cipher ?? "negotiated", "auth", Auth, "needsLogin", NeedsLogin && InlineUser == null, "warnings", Warnings.ToArray());
        }
    }

    static class Hex
    {
        public static bool Try(string s, out byte[] b)
        {
            b = null;
            if (s.Length % 2 != 0) return false;
            var r = new byte[s.Length / 2];
            for (int i = 0; i < r.Length; i++) if (!byte.TryParse(s.Substring(2 * i, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out r[i])) return false;
            b = r; return true;
        }
    }

    static class Net
    {
        public static bool IsV4(string s) { return s != null && s.Split('.').Length == 4 && IPAddress.TryParse(s, out IPAddress a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork; }

        public static uint ToUint(string ip) { var b = IPAddress.Parse(ip).GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
        public static string FromUint(uint v) { return (v >> 24) + "." + (v >> 16 & 255) + "." + (v >> 8 & 255) + "." + (v & 255); }

        public static int Prefix(string mask)
        {
            if (!IsV4(mask)) return -1;
            uint m = ToUint(mask); int n = 0;
            while (n < 32 && (m & 0x80000000u) != 0) { m <<= 1; n++; }
            return m == 0 ? n : -1;
        }

        /// <summary>"net mask" as net/prefix, or null when it is not a plain IPv4 route.</summary>
        public static string Cidr(string net, string mask)
        {
            if (!IsV4(net)) return null;
            int p = mask == null || mask == "default" ? 32 : Prefix(mask);
            if (p < 0) return null;
            uint m = p == 0 ? 0 : 0xffffffffu << (32 - p);
            return FromUint(ToUint(net) & m) + "/" + p;
        }
    }

    static class Pem
    {
        public static List<byte[]> Blocks(string text, string label)
        {
            var list = new List<byte[]>();
            string begin = "-----BEGIN " + label + "-----", end = "-----END " + label + "-----";
            int at = 0;
            while ((at = text.IndexOf(begin, at, StringComparison.Ordinal)) >= 0)
            {
                int to = text.IndexOf(end, at, StringComparison.Ordinal);
                if (to < 0) throw new UserError("The file is cut off inside a " + label);
                try { list.Add(Convert.FromBase64String(new string(text.Substring(at + begin.Length, to - at - begin.Length).Where(ch => !char.IsWhiteSpace(ch)).ToArray()))); }
                catch (FormatException) { throw new UserError("A " + label + " in the file is damaged"); }
                at = to + end.Length;
            }
            return list;
        }

        public static X509Certificate2 Cert(byte[] der, string what)
        {
            try { return new X509Certificate2(der); } catch (CryptographicException) { throw new UserError("The <" + what + "> certificate in the file is damaged"); }
        }

        public static byte[] StaticKey(string text, string what)
        {
            const string begin = "-----BEGIN OpenVPN Static key V1-----", end = "-----END OpenVPN Static key V1-----";
            int a = text.IndexOf(begin, StringComparison.Ordinal), b = text.IndexOf(end, StringComparison.Ordinal);
            if (a >= 0 && b > a && Hex.Try(new string(text.Substring(a + begin.Length, b - a - begin.Length).Where(ch => !char.IsWhiteSpace(ch)).ToArray()), out byte[] key) && key.Length == 256) return key;
            throw new UserError("The <" + what + "> key in the file is damaged");
        }

        public static X509Certificate2 CertWithKey(string cert, string key)
        {
            var der = Blocks(cert, "CERTIFICATE").FirstOrDefault();
            if (der == null) throw new UserError("The <cert> certificate is missing or damaged");
            if (key.Contains("ENCRYPTED")) throw new UserError("The private key in the file is protected with a password, which is not supported");
            var c = Cert(der, "cert");
            try
            {
                var p8 = Blocks(key, "PRIVATE KEY").FirstOrDefault();
                if (c.PublicKey.Oid.Value == "1.2.840.113549.1.1.1")
                {
                    var rsa = RSA.Create();
                    if (p8 != null) rsa.ImportPkcs8PrivateKey(p8, out _); else rsa.ImportRSAPrivateKey(Blocks(key, "RSA PRIVATE KEY").First(), out _);
                    return c.CopyWithPrivateKey(rsa);
                }
                if (c.PublicKey.Oid.Value == "1.2.840.10045.2.1")
                {
                    var ec = ECDsa.Create();
                    if (p8 != null) ec.ImportPkcs8PrivateKey(p8, out _); else ec.ImportECPrivateKey(Blocks(key, "EC PRIVATE KEY").First(), out _);
                    return c.CopyWithPrivateKey(ec);
                }
            }
            catch (Exception e) when (!(e is UserError)) { throw new UserError("The <key> does not fit the <cert>, or is damaged"); }
            throw new UserError("The client certificate uses a key type that is not supported (RSA or ECDSA)");
        }
    }

    static class Json
    {
        public static string Object(params object[] kv)
        {
            var sb = new StringBuilder("{");
            for (int i = 0; i < kv.Length; i += 2) { if (i > 0) sb.Append(','); Value(sb, kv[i]); sb.Append(':'); Value(sb, kv[i + 1]); }
            return sb.Append('}').ToString();
        }

        static void Value(StringBuilder sb, object v)
        {
            if (v == null) sb.Append("null");
            else if (v is bool b) sb.Append(b ? "true" : "false");
            else if (v is int || v is long) sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
            else if (v is string[] a) { sb.Append('['); for (int i = 0; i < a.Length; i++) { if (i > 0) sb.Append(','); Value(sb, a[i]); } sb.Append(']'); }
            else
            {
                sb.Append('"');
                foreach (char ch in v.ToString())
                    if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
                    else if (ch < 32 || ch > 126) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                sb.Append('"');
            }
        }
    }
}
