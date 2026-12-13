using System;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace Doorbell
{
    /// <summary>
    /// The quick-reply menu under the picture: Up and Down move between the replies, OK sends the one in focus. While the
    /// popup is on screen it takes Up, Down and OK (as Vetro's number pad does for its keys); Return still closes it.
    /// OK sends on the press; holding it (auto-repeat) or pressing it again within 2 s sends nothing more.
    /// </summary>
    internal sealed class ReplyMenu
    {
        public const double Cooldown = 2.0;
        private readonly int _count;
        private bool _okDown;
        private double _lastSend = double.NegativeInfinity;

        public int Focus { get; private set; }
        public int Count { get { return _count; } }

        public ReplyMenu(int count) { _count = Math.Max(0, count); }

        /// <summary>OK on a Samsung remote is "Return" (Back is XF86Back); a keyboard's Enter key is KP_Enter or Return.</summary>
        public static bool IsOk(string key) { return key == "Return" || key == "KP_Enter" || key == "Select"; }

        /// <summary>A key went down: true when the menu used it.</summary>
        public bool Down(string key, double now, out int send)
        {
            send = -1;
            if (_count == 0) return false;
            if (key == "Up") { if (Focus > 0) Focus--; return true; }
            if (key == "Down") { if (Focus < _count - 1) Focus++; return true; }
            if (!IsOk(key)) return false;
            if (_okDown) return true;              // auto-repeat while OK is held
            _okDown = true;
            if (now - _lastSend < Cooldown) return true;
            _lastSend = now;
            send = Focus;
            return true;
        }

        public void Up(string key) { if (IsOk(key)) _okDown = false; }
    }

    /// <summary>Posts the chosen reply to Home Assistant's webhook: {"reply": "...", "index": n} as JSON, over plain HTTP.</summary>
    internal static class ReplySender
    {
        public static string Json(string reply, int index)
        {
            var sb = new StringBuilder("{\"reply\":\"");
            foreach (char c in reply ?? "")
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append("\",\"index\":").Append(index).Append('}').ToString();
        }

        /// <summary>Null when Home Assistant answered 200, otherwise why not.</summary>
        public static string Post(string url, string reply, int index, int timeoutMs = 5000)
        {
            Uri u;
            try { u = FrameSource.Check(url); } catch (ArgumentException ex) { return ex.Message; }
            byte[] body = Encoding.UTF8.GetBytes(Json(reply, index));
            try
            {
                using (var tcp = new TcpClient())
                {
                    var ar = tcp.BeginConnect(u.Host, u.Port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) return "Home Assistant did not answer";
                    tcp.EndConnect(ar);
                    tcp.ReceiveTimeout = timeoutMs; tcp.SendTimeout = timeoutMs;
                    var ns = tcp.GetStream();
                    string head = "POST " + u.PathAndQuery + " HTTP/1.0\r\nHost: " + u.Host + (u.IsDefaultPort ? "" : ":" + u.Port) +
                        "\r\nUser-Agent: vetro-doorbell\r\nContent-Type: application/json\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n";
                    byte[] h = Encoding.ASCII.GetBytes(head);
                    ns.Write(h, 0, h.Length);
                    ns.Write(body, 0, body.Length);
                    var input = new BufferedInput(ns);
                    int code; string reason; System.Collections.Generic.Dictionary<string, string> headers;
                    FrameSource.ReadHead(input, out code, out reason, out headers);
                    return code >= 200 && code < 300 ? null : "HTTP " + code + " " + reason;
                }
            }
            catch (Exception ex) { return FrameSource.Short(ex); }
        }
    }
}
