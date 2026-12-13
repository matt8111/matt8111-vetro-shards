using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Doorbell
{
    /// <summary>
    /// Pictures from the camera over plain HTTP, on a background thread. Two kinds of address work:
    /// an MJPEG stream (Content-Type multipart/x-mixed-replace, as go2rtc's /api/stream.mjpeg and Frigate's /api/&lt;camera&gt;
    /// send) and a single JPEG (go2rtc's /api/frame.jpeg, Frigate's latest.jpg, Reolink's cmd=Snap), fetched again every
    /// poll interval. Requests are HTTP/1.0 so servers answer without chunked encoding; chunked is decoded anyway.
    /// user:password in the address is sent as Basic authentication.
    /// </summary>
    internal sealed class FrameSource
    {
        public const int MaxFrame = 8 * 1024 * 1024;
        private const int MaxHead = 16 * 1024;

        private readonly Uri _uri;
        private readonly int _pollMs;
        private readonly Action<byte[]> _frame;
        private readonly Action<string> _status;
        private readonly Action<string> _log;
        private volatile bool _stop;
        private volatile int _delivered;
        private Thread _thread;
        private TcpClient _tcp;

        public string Kind { get; private set; }

        public FrameSource(string url, int pollMs, Action<byte[]> frame, Action<string> status, Action<string> log)
        {
            _uri = Check(url);
            _pollMs = Math.Max(50, Math.Min(5000, pollMs));
            _frame = f => { _delivered++; frame(f); }; _status = status; _log = log;
        }

        public static Uri Check(string url)
        {
            Uri u;
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out u)) throw new ArgumentException("not an address: " + url);
            if (u.Scheme == "https") throw new ArgumentException("https is not supported: use the camera's or server's http address");
            if (u.Scheme != "http") throw new ArgumentException("the address must start with http://");
            return u;
        }

        public void Start()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "doorbell-frames" };
            _thread.Start();
        }

        public void Stop()
        {
            _stop = true;
            try { var t = _tcp; if (t != null) t.Close(); } catch (Exception) { }
        }

        private void Run()
        {
            int backoff = 500;
            while (!_stop)
            {
                int before = _delivered;
                try { RunOnce(); backoff = 500; }
                catch (Exception ex)
                {
                    if (_stop) break;
                    string why = Short(ex);
                    _log("source: " + why);
                    // A stream that gave pictures and then ended is asked again at once; a failing one less and less often.
                    if (_delivered > before) { Sleep(150); backoff = 500; continue; }
                    _status("No picture: " + why);
                    Sleep(backoff);
                    backoff = Math.Min(backoff * 2, 4000);
                }
            }
        }

        private void Sleep(int ms)
        {
            for (int left = ms; left > 0 && !_stop; left -= 50) Thread.Sleep(Math.Min(50, left));
        }

        public static string Short(Exception ex)
        {
            var se = ex as SocketException ?? ex.InnerException as SocketException;
            if (se != null) return se.SocketErrorCode == SocketError.ConnectionRefused ? "connection refused" :
                se.SocketErrorCode == SocketError.TimedOut ? "timed out" : se.SocketErrorCode == SocketError.HostNotFound ? "host not found" :
                se.SocketErrorCode.ToString();
            string m = ex.Message ?? ex.GetType().Name;
            return m.Length > 90 ? m.Substring(0, 90) : m;
        }

        /// <summary>One connection: a stream until it ends, or one picture.</summary>
        private void RunOnce()
        {
            long started = Environment.TickCount;
            using (var tcp = new TcpClient())
            {
                _tcp = tcp;
                var ar = tcp.BeginConnect(_uri.Host, _uri.Port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(4000)) throw new IOException("timed out connecting to " + _uri.Host + ":" + _uri.Port);
                tcp.EndConnect(ar);
                tcp.NoDelay = true;
                tcp.ReceiveTimeout = 8000;
                tcp.SendTimeout = 4000;
                var ns = tcp.GetStream();
                byte[] req = Encoding.ASCII.GetBytes(Request(_uri));
                ns.Write(req, 0, req.Length);
                var input = new BufferedInput(ns);
                int code; string reason; Dictionary<string, string> head;
                ReadHead(input, out code, out reason, out head);
                if (code != 200) throw new IOException("HTTP " + code + " " + reason);
                string te, ct, cl;
                head.TryGetValue("transfer-encoding", out te);
                head.TryGetValue("content-type", out ct);
                head.TryGetValue("content-length", out cl);
                if (te != null && te.ToLowerInvariant().Contains("chunked")) { input = new BufferedInput(new ChunkedStream(input)); cl = null; }
                ct = (ct ?? "").Trim();
                string lower = ct.ToLowerInvariant();
                if (lower.StartsWith("multipart/"))
                {
                    if (Kind != "stream") { Kind = "stream"; _log("source: MJPEG stream (" + ct + ")"); }
                    ReadMultipart(input, Boundary(ct));
                    throw new IOException("the stream ended");
                }
                if (lower.StartsWith("image/") || lower.Length == 0)
                {
                    byte[] body = ReadBody(input, cl);
                    if (!LooksLikeJpeg(body)) throw new IOException("the answer is not a JPEG picture (" + (ct.Length == 0 ? "no type" : ct) + ")");
                    if (Kind != "snapshot") { Kind = "snapshot"; _log("source: single pictures every " + _pollMs + " ms"); }
                    _frame(TrimJpeg(body));
                }
                else
                {
                    byte[] body = ReadBody(input, cl, 4096);
                    string text = Encoding.UTF8.GetString(body).Replace('\n', ' ').Replace('\r', ' ').Trim();
                    throw new IOException("not a picture (" + ct + ")" + (text.Length > 0 ? ": " + (text.Length > 70 ? text.Substring(0, 70) : text) : ""));
                }
            }
            // A single picture: ask again after the poll interval, counted from the start of this request.
            int wait = _pollMs - (int)(Environment.TickCount - started);
            if (wait > 0) Sleep(wait);
        }

        public static string Request(Uri u)
        {
            var sb = new StringBuilder();
            sb.Append("GET ").Append(u.PathAndQuery).Append(" HTTP/1.0\r\n");
            sb.Append("Host: ").Append(u.Host).Append(u.IsDefaultPort ? "" : ":" + u.Port).Append("\r\n");
            sb.Append("User-Agent: vetro-doorbell\r\nAccept: image/jpeg, multipart/x-mixed-replace, */*\r\nConnection: close\r\n");
            if (!string.IsNullOrEmpty(u.UserInfo))
            {
                string cred = Uri.UnescapeDataString(u.UserInfo);
                sb.Append("Authorization: Basic ").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(cred))).Append("\r\n");
            }
            sb.Append("\r\n");
            return sb.ToString();
        }

        public static void ReadHead(BufferedInput input, out int code, out string reason, out Dictionary<string, string> head)
        {
            string status = input.ReadLine(MaxHead);
            if (status == null) throw new IOException("the server closed the connection");
            string[] p = status.Split(new[] { ' ' }, 3);
            if (p.Length < 2 || !p[0].StartsWith("HTTP/") || !int.TryParse(p[1], out code)) throw new IOException("not an HTTP answer");
            reason = p.Length > 2 ? p[2] : "";
            head = ReadHeaders(input);
        }

        public static Dictionary<string, string> ReadHeaders(BufferedInput input)
        {
            var head = new Dictionary<string, string>();
            int total = 0;
            while (true)
            {
                string line = input.ReadLine(MaxHead);
                if (line == null) throw new IOException("the answer ended inside its headers");
                if (line.Length == 0) return head;
                total += line.Length;
                if (total > MaxHead) throw new IOException("headers too long");
                int c = line.IndexOf(':');
                if (c > 0) head[line.Substring(0, c).Trim().ToLowerInvariant()] = line.Substring(c + 1).Trim();
            }
        }

        public static string Boundary(string contentType)
        {
            foreach (string part in contentType.Split(';'))
            {
                string t = part.Trim();
                if (t.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase))
                {
                    string b = t.Substring(9).Trim().Trim('"');
                    return b.Length > 0 ? b : null;
                }
            }
            return null;
        }

        private static byte[] ReadBody(BufferedInput input, string contentLength, int max = MaxFrame)
        {
            int n;
            if (contentLength != null && int.TryParse(contentLength, out n) && n >= 0)
            {
                if (n > max) throw new IOException("picture too large (" + n + " bytes)");
                return input.ReadExact(n);
            }
            return input.ReadToEnd(max);
        }

        /// <summary>Parts of a multipart stream, until it ends. With a boundary each part is read by its Content-Length, or up to
        /// the next boundary when it has none (Frigate). Without a boundary, JPEG start and end markers delimit the pictures.</summary>
        public void ReadMultipart(BufferedInput input, string boundary)
        {
            if (boundary == null) { ReadMarkers(input); return; }
            // RFC 2046 puts "--" before the declared boundary; some cameras declare it with the dashes already in it.
            string dash = null;
            while (dash == null)
            {
                if (_stop) return;
                string line = input.ReadLine(MaxHead);
                if (line == null) return;
                if (line.StartsWith("--" + boundary)) dash = "--" + boundary;
                else if (boundary.StartsWith("--") && line.StartsWith(boundary)) dash = boundary;
                if (dash != null && line == dash + "--") return;
            }
            byte[] delim = Encoding.ASCII.GetBytes("\r\n" + dash);
            while (!_stop)
            {
                Dictionary<string, string> h = ReadHeaders(input);
                string cl;
                byte[] body;
                bool atBoundary;
                int n;
                if (h.TryGetValue("content-length", out cl) && int.TryParse(cl, out n) && n >= 0)
                {
                    if (n > MaxFrame) throw new IOException("picture too large (" + n + " bytes)");
                    body = input.ReadExact(n);
                    atBoundary = false;
                }
                else
                {
                    body = input.ReadUntil(delim, MaxFrame);
                    if (body == null) return;
                    atBoundary = true;
                }
                if (LooksLikeJpeg(body)) _frame(TrimJpeg(body));
                if (atBoundary)
                {
                    string rest = input.ReadLine(MaxHead);   // "" or "--" at the end of the stream
                    if (rest == null || rest.StartsWith("--")) return;
                }
                else
                {
                    while (true)
                    {
                        string line = input.ReadLine(MaxHead);
                        if (line == null) return;
                        if (line.StartsWith(dash)) { if (line == dash + "--") return; break; }
                    }
                }
            }
        }

        private void ReadMarkers(BufferedInput input)
        {
            byte[] soi = { 0xFF, 0xD8 }, eoi = { 0xFF, 0xD9 };
            while (!_stop)
            {
                if (input.ReadUntil(soi, MaxFrame) == null) return;
                byte[] rest = input.ReadUntil(eoi, MaxFrame);
                if (rest == null) return;
                var jpeg = new byte[rest.Length + 4];
                jpeg[0] = 0xFF; jpeg[1] = 0xD8;
                Buffer.BlockCopy(rest, 0, jpeg, 2, rest.Length);
                jpeg[jpeg.Length - 2] = 0xFF; jpeg[jpeg.Length - 1] = 0xD9;
                _frame(jpeg);
            }
        }

        public static bool LooksLikeJpeg(byte[] b) { return b != null && b.Length > 4 && b[0] == 0xFF && b[1] == 0xD8; }

        /// <summary>Drops whatever follows the last end-of-image marker (Frigate sends an extra CRLF after each picture).</summary>
        public static byte[] TrimJpeg(byte[] b)
        {
            for (int i = b.Length - 2; i >= 2 && i >= b.Length - 64; i--)
                if (b[i] == 0xFF && b[i + 1] == 0xD9)
                {
                    if (i + 2 == b.Length) return b;
                    var t = new byte[i + 2];
                    Buffer.BlockCopy(b, 0, t, 0, t.Length);
                    return t;
                }
            return b;
        }
    }

    /// <summary>A read buffer over a stream, with the line, length and delimiter reads HTTP needs.</summary>
    internal sealed class BufferedInput : Stream
    {
        private readonly Stream _in;
        private byte[] _buf = new byte[64 * 1024];
        private int _pos, _len;

        public BufferedInput(Stream inner) { _in = inner; }

        private bool Fill()
        {
            if (_pos > 0 && _pos == _len) { _pos = 0; _len = 0; }
            if (_len == _buf.Length)
            {
                if (_pos > 0) { Buffer.BlockCopy(_buf, _pos, _buf, 0, _len - _pos); _len -= _pos; _pos = 0; }
                else Array.Resize(ref _buf, _buf.Length * 2);
            }
            int n = _in.Read(_buf, _len, _buf.Length - _len);
            if (n <= 0) return false;
            _len += n;
            return true;
        }

        /// <summary>A line without its CRLF (or LF); null at the end of the stream.</summary>
        public string ReadLine(int max)
        {
            var sb = new StringBuilder();
            while (true)
            {
                if (_pos == _len && !Fill()) return sb.Length > 0 ? sb.ToString() : null;
                byte c = _buf[_pos++];
                if (c == '\n') { if (sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--; return sb.ToString(); }
                sb.Append((char)c);
                if (sb.Length > max) throw new IOException("line too long");
            }
        }

        public byte[] ReadExact(int n)
        {
            var o = new byte[n];
            int got = 0;
            while (got < n)
            {
                if (_pos == _len && !Fill()) throw new IOException("the answer ended early");
                int k = Math.Min(n - got, _len - _pos);
                Buffer.BlockCopy(_buf, _pos, o, got, k);
                _pos += k; got += k;
            }
            return o;
        }

        public byte[] ReadToEnd(int max)
        {
            var ms = new MemoryStream();
            while (true)
            {
                if (_pos == _len && !Fill()) return ms.ToArray();
                ms.Write(_buf, _pos, _len - _pos);
                _pos = _len;
                if (ms.Length > max) throw new IOException("picture too large");
            }
        }

        /// <summary>The bytes before the next <paramref name="delim"/>, which is consumed too; null if the stream ends first.</summary>
        public byte[] ReadUntil(byte[] delim, int max)
        {
            int rel = 0;   // bytes after _pos already searched without a match starting there
            while (true)
            {
                int idx = IndexOf(_buf, _pos, _len, delim, _pos + rel);
                if (idx >= 0)
                {
                    var o = new byte[idx - _pos];
                    Buffer.BlockCopy(_buf, _pos, o, 0, o.Length);
                    _pos = idx + delim.Length;
                    return o;
                }
                if (_len - _pos > max) throw new IOException("picture too large");
                rel = Math.Max(0, _len - _pos - delim.Length + 1);
                if (!Fill()) return null;
            }
        }

        private static int IndexOf(byte[] b, int start, int end, byte[] d, int from)
        {
            for (int i = Math.Max(start, from); i <= end - d.Length; i++)
            {
                if (b[i] != d[0]) continue;
                int k = 1;
                while (k < d.Length && b[i + k] == d[k]) k++;
                if (k == d.Length) return i;
            }
            return -1;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos == _len && !Fill()) return 0;
            int k = Math.Min(count, _len - _pos);
            Buffer.BlockCopy(_buf, _pos, buffer, offset, k);
            _pos += k;
            return k;
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }

    /// <summary>Decodes Transfer-Encoding: chunked.</summary>
    internal sealed class ChunkedStream : Stream
    {
        private readonly BufferedInput _in;
        private int _left;
        private bool _done;

        public ChunkedStream(BufferedInput input) { _in = input; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_done) return 0;
            if (_left == 0)
            {
                string line = _in.ReadLine(1024);
                if (line != null && line.Length == 0) line = _in.ReadLine(1024);   // the CRLF after the previous chunk
                if (line == null) { _done = true; return 0; }
                int semi = line.IndexOf(';');
                if (semi >= 0) line = line.Substring(0, semi);
                if (!int.TryParse(line.Trim(), System.Globalization.NumberStyles.HexNumber, null, out _left) || _left < 0) throw new IOException("bad chunk size");
                if (_left == 0) { _done = true; return 0; }
            }
            int n = _in.Read(buffer, offset, Math.Min(count, _left));
            if (n <= 0) { _done = true; return 0; }
            _left -= n;
            return n;
        }

        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
    }
}
