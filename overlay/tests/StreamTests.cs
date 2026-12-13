using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Doorbell;

// dotnet run -c Release --project overlay/tests -- PORT FRAMES_DIR   (with tests/fake_camera.py PORT FRAMES_DIR running)
internal static class StreamTests
{
    private static int _fails;

    private static int Main(string[] args)
    {
        int port = int.Parse(args[0]);
        var originals = Directory.GetFiles(args[1], "*.jpg").OrderBy(p => p).Select(File.ReadAllBytes).ToList();
        string Base(string path) { return "http://127.0.0.1:" + port + path; }

        Expect("go2rtc MJPEG (Content-Length per part)", Base("/go2rtc/stream.mjpeg?src=doorbell"), 6, originals, "stream");
        Expect("chunked transfer, quoted boundary", Base("/chunked"), 5, originals, "stream");
        Expect("Frigate MJPEG (no Content-Length, extra CRLF)", Base("/frigate/doorbell?fps=5&h=480"), 6, originals, "stream");
        Expect("boundary declared with dashes", Base("/dashes"), 4, originals, "stream");
        Expect("multipart without a boundary", Base("/noboundary"), 4, originals, "stream");
        Expect("single picture, polled", Base("/snap.jpg"), 3, originals, "snapshot", 100);
        Expect("single picture without Content-Length", Base("/snap-nolen.jpg"), 2, originals, "snapshot", 100);
        Expect("Basic authentication from the address", "http://admin:p%40ss%20w@127.0.0.1:" + port + "/auth", 2, originals, "snapshot", 100);
        ExpectError("JSON instead of a picture", Base("/json"), "not a picture (application/json): [{\"cmd\":\"Snap\"");
        ExpectError("wrong password", Base("/auth"), "HTTP 401");
        ExpectError("not found", Base("/missing"), "HTTP 404");
        ExpectError("nothing listening", "http://127.0.0.1:1/x", "connection refused");

        Check("https refused", Throws(() => FrameSource.Check("https://cam/x")).Contains("https is not supported"));
        Check("rtsp refused", Throws(() => FrameSource.Check("rtsp://cam/x")).Contains("must start with http://"));
        string req = FrameSource.Request(new Uri("http://u:p@cam.lan:1984/api/frame.jpeg?src=door"));
        Check("request line is HTTP/1.0 with the query", req.StartsWith("GET /api/frame.jpeg?src=door HTTP/1.0\r\nHost: cam.lan:1984\r\n"));
        Check("Basic auth header", req.Contains("Authorization: Basic dTpw\r\n"));
        Check("default port left out of Host", FrameSource.Request(new Uri("http://cam/x")).Contains("Host: cam\r\n"));
        Check("boundary parsing", FrameSource.Boundary("multipart/x-mixed-replace; boundary=\"frame\"") == "frame" &&
            FrameSource.Boundary("multipart/x-mixed-replace") == null);
        Check("TrimJpeg drops the trailing CRLF", FrameSource.TrimJpeg(new byte[] { 0xFF, 0xD8, 1, 2, 0xFF, 0xD9, 13, 10 }).Length == 6);

        // Layout: 8" 4:3 picture on a 55" 1920x1080 screen, top right, 48 px margin.
        var l = Layout.Compute(1920, 1080, 55, 8, 4.0 / 3, "top-right", 48, 0, 0);
        Console.WriteLine("    layout 1080p: window " + l.Window + " picture " + l.Video.W + "x" + l.Video.H);
        Check("8\" 4:3 picture is 256x192 at 1080p", l.Video.W == 256 && l.Video.H == 192);
        Check("top-right corner with margin", l.Window.X + l.Window.W == 1920 - 48 && l.Window.Y == 48);
        double diag = Math.Sqrt(l.Video.W * l.Video.W + l.Video.H * l.Video.H) / l.PxPerInch;
        Check("picture diagonal is 8 inches", Math.Abs(diag - 8) < 0.02);
        var l4 = Layout.Compute(3840, 2160, 55, 8, 4.0 / 3, "top-right", 48, 0, 0);
        Check("same physical size on a 4K compositor", l4.Video.W == 513 && l4.Video.H == 385 && l4.Window.X + l4.Window.W == 3840 - 96);
        var lb = Layout.Compute(1920, 1080, 55, 8, 16.0 / 9, "bottom-left", 20, 5, -5);
        Check("bottom-left with nudge, 16:9", lb.Window.X == 25 && lb.Window.Y + lb.Window.H == 1080 - 25 && lb.Video.W == 279);
        var big = Layout.Compute(1920, 1080, 55, 60, 4.0 / 3, "top-right", 48, 0, 0);
        Check("never larger than 90% of the screen", big.Window.H <= 1080 * 0.9 + 1);
        Check("aspect parsing", Math.Abs(Layout.ParseAspect("16:9") - 16.0 / 9) < 1e-9 && Math.Abs(Layout.ParseAspect("garbage") - 4.0 / 3) < 1e-9);
        var fit = Layout.Fit(640, 360, new Rect(4, 4, 256, 192), true);
        Check("cover fills the box", fit.H == 192 && fit.W == 341 && fit.X == 4 + (256 - 341) / 2);
        var con = Layout.Fit(640, 360, new Rect(4, 4, 256, 192), false);
        Check("contain shows all of it", con.W == 256 && con.H == 144);
        Check("clock text", Paint.Clock(80) == "1:20" && Paint.Clock(0.2) == "0:01" && Paint.Clock(-3) == "0:00");
        var px = Paint.Filled(20, 20, 6, 0xFF0000, 1);
        Check("rounded corner is transparent, middle opaque", px[0] == 0 && px[10 * 20 + 10] == 0xFFFF0000);
        var frame = Paint.Frame(40, 30, 8, new Rect(4, 4, 32, 22), 4, 0x10161F, 0.94, 1.5, 0xFFFFFF, 0.24);
        Check("frame: hole is transparent", frame[15 * 40 + 20] == 0);
        Check("frame: edge pixel has the light line", ((frame[15 * 40 + 0] >> 16) & 255) > 0x30);

        var back = new BackKey();
        Check("Return: other keys ignored", !back.Down("Up", 0) && !back.Pending);
        Check("Return: closes on release, not on press", back.Down("XF86Back", 1) && back.Pending && !back.Up("Return") && back.Up("XF86Back") && !back.Pending);
        Check("Return: a release without a press does nothing", !back.Up("XF86Back"));
        back.Down("XF86Back", 10); back.Down("XF86Back", 10.4);   // auto-repeat
        Check("Return: a lost release closes after 1.5 s", !back.Overdue(11.4) && back.Overdue(11.6) && !back.Pending);

        Console.WriteLine(_fails == 0 ? "\nall stream tests passed" : "\n" + _fails + " FAILED");
        return _fails == 0 ? 0 : 1;
    }

    private static void Expect(string name, string url, int want, List<byte[]> originals, string kind, int pollMs = 250)
    {
        var got = new List<byte[]>();
        var statuses = new List<string>();
        var src = new FrameSource(url, pollMs, f => { lock (got) got.Add(f); }, s => { lock (statuses) statuses.Add(s); }, s => { });
        src.Start();
        var until = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < until) { lock (got) if (got.Count >= want) break; Thread.Sleep(20); }
        src.Stop();
        List<byte[]> copy; lock (got) copy = got.ToList();
        bool allKnown = copy.Count > 0 && copy.All(f => originals.Any(o => o.SequenceEqual(f)));
        Check(name + ": " + copy.Count + " pictures, byte-identical", copy.Count >= want && allKnown && src.Kind == kind,
            "kind=" + src.Kind + " statuses=" + string.Join(" | ", statuses.Take(3)));
    }

    private static void ExpectError(string name, string url, string want)
    {
        string first = null;
        var src = new FrameSource(url, 100, f => { }, s => { if (first == null) first = s; }, s => { });
        src.Start();
        var until = DateTime.UtcNow.AddSeconds(5);
        while (first == null && DateTime.UtcNow < until) Thread.Sleep(20);
        src.Stop();
        Check(name + " -> \"" + first + "\"", first != null && first.Contains(want));
    }

    private static string Throws(Action a) { try { a(); return ""; } catch (Exception e) { return e.Message; } }

    private static void Check(string name, bool ok, string detail = null)
    {
        Console.WriteLine((ok ? "ok  " : "FAIL ") + name + (ok || detail == null ? "" : "  (" + detail + ")"));
        if (!ok) _fails++;
    }
}
