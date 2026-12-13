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

        // The ding-dong: made in code, played through audio-io or the first command-line player that works.
        short[] pcm = Chime.Synthesize(100);
        int peak = pcm.Max(v => Math.Abs((int)v));
        Check("ding-dong: 2.6 s at 44.1 kHz, loud but not clipped", pcm.Length == (int)(Chime.Rate * 2.6) && peak > 28000 && peak <= 29200);
        Check("ding-dong: quieter at a lower volume", Chime.Synthesize(50).Max(v => Math.Abs((int)v)) < peak / 3 && Chime.Synthesize(0).All(v => v == 0));
        Check("ding-dong: the dong starts at 0.55 s", Math.Abs((int)pcm[(int)(Chime.Rate * 0.54)]) < Math.Abs((int)pcm[(int)(Chime.Rate * 0.5505)]) + 30000 &&
            pcm.Skip((int)(Chime.Rate * 0.56)).Take(400).Max(v => Math.Abs((int)v)) > pcm.Skip((int)(Chime.Rate * 0.50)).Take(400).Max(v => Math.Abs((int)v)));
        Check("ding-dong: ends in silence", pcm.Skip(pcm.Length - 50).All(v => Math.Abs((int)v) < 50));
        byte[] wav = Chime.Wav(pcm);
        Check("ding-dong: a valid 16-bit mono WAV", wav.Length == 44 + pcm.Length * 2 && System.Text.Encoding.ASCII.GetString(wav, 0, 4) == "RIFF" &&
            BitConverter.ToInt32(wav, 24) == 44100 && BitConverter.ToInt16(wav, 22) == 1 && BitConverter.ToInt16(wav, 34) == 16);
        string outWav = Environment.GetEnvironmentVariable("CHIME_OUT");
        if (!string.IsNullOrEmpty(outWav)) File.WriteAllBytes(outWav, Chime.Wav(Chime.Synthesize(70)));
        string outScript = Environment.GetEnvironmentVariable("CHIME_SCRIPT_OUT");
        if (!string.IsNullOrEmpty(outScript)) File.WriteAllText(outScript, Chime.PlayerScript("/tmp/vetro-doorbell/chime.wav", "/tmp/vetro-doorbell/chime.rc", null));

        // No audio-io on a desktop: the players are tried in order. Stand-ins first on PATH: paplay fails, aplay plays.
        string bin = Path.Combine(Path.GetTempPath(), "chime-bin-" + Environment.ProcessId), run = Path.Combine(Path.GetTempPath(), "chime-run-" + Environment.ProcessId);
        Directory.CreateDirectory(bin); Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(bin, "paplay"), "#!/bin/sh\nexit 1\n");
        File.WriteAllText(Path.Combine(bin, "aplay"), "#!/bin/sh\nfor a; do f=$a; done\ncp \"$f\" " + run + "/played.wav\necho \"$@\" > " + run + "/args\n");
        foreach (string f in new[] { "paplay", "aplay" }) System.Diagnostics.Process.Start("chmod", "+x " + Path.Combine(bin, f)).WaitForExit();
        string oldPath = Environment.GetEnvironmentVariable("PATH");
        // libc's system() runs the players: the stand-ins go on the native PATH (setenv), which .NET's own setter does not reach.
        Doorbell.Native.Libc.setenv("PATH", bin + ":" + oldPath, 1);
        var chimeLog = new List<string>();
        Chime.Play(70, run, m => chimeLog.Add(m));
        Check("ding-dong: audio-io missing here, so it falls back (" + string.Join(" | ", chimeLog) + ")",
            chimeLog.Count == 2 && chimeLog[0].Contains("audio-io library missing") && chimeLog[1] == "ding-dong played (aplay)");
        Check("ding-dong: aplay got the WAV", File.Exists(Path.Combine(run, "played.wav")) &&
            File.ReadAllBytes(Path.Combine(run, "played.wav")).SequenceEqual(Chime.Wav(Chime.Synthesize(70))) && File.ReadAllText(Path.Combine(run, "args")).StartsWith("-q "));
        chimeLog.Clear(); File.Delete(Path.Combine(run, "played.wav"));
        Chime.Play(70, run, m => chimeLog.Add(m));
        Check("ding-dong: the next time goes straight to what worked, quietly", chimeLog.Count == 0 && File.Exists(Path.Combine(run, "played.wav")));
        Doorbell.Native.Libc.setenv("PATH", oldPath, 1);
        string script = Chime.PlayerScript("/tmp/it's.wav", "/tmp/rc", null);
        Check("ding-dong: the player script tries paplay, aplay, gst-launch-1.0, then says none", script.IndexOf("paplay '/tmp/it'\\''s.wav'") > 0 &&
            script.IndexOf("aplay -q") > script.IndexOf("paplay") && script.IndexOf("gst-launch-1.0 -q") > script.IndexOf("aplay -q") && script.Contains("echo none > '/tmp/rc'"));
        Check("ding-dong: only the player that worked, next time", !Chime.PlayerScript("/a.wav", "/rc", "aplay").Contains("paplay"));
        System.Diagnostics.Process.Start("sh", "-n -c \"" + script.Replace("\"", "\\\"").Replace("$", "\\$") + "\"").WaitForExit();

        // The reply menu.
        var menu = new ReplyMenu(2);
        int send;
        Check("menu: Up at the top stays, Down moves", menu.Down("Up", 0, out send) && menu.Focus == 0 && menu.Down("Down", 0, out send) && menu.Focus == 1 &&
            menu.Down("Down", 0, out send) && menu.Focus == 1 && send == -1);
        Check("menu: OK sends the focused reply", menu.Down("Return", 10, out send) && send == 1);
        Check("menu: holding OK sends once", menu.Down("Return", 10.2, out send) && send == -1);
        menu.Up("Return");
        Check("menu: OK again within 2 s sends nothing", menu.Down("Return", 11, out send) && send == -1);
        menu.Up("Return");
        Check("menu: after 2 s it sends again", menu.Down("KP_Enter", 12.5, out send) && send == 1);
        Check("menu: Back and other keys are not its own", !menu.Down("XF86Back", 20, out send) && !menu.Down("Left", 20, out send));
        Check("menu: no replies, no keys", !new ReplyMenu(0).Down("Return", 0, out send) && !new ReplyMenu(0).Down("Up", 0, out send));
        Check("reply JSON is escaped", ReplySender.Json("Say \"hi\"\\ok", 1) == "{\"reply\":\"Say \\\"hi\\\"\\\\ok\",\"index\":1}");
        string hook = "/tmp/fake_webhook_" + port + ".jsonl";
        try { File.Delete(hook); } catch (Exception) { }
        string why = ReplySender.Post("http://127.0.0.1:" + port + "/webhook/tv-doorbell-reply-abc", "Leave it at the door", 1);
        string got = File.Exists(hook) ? File.ReadAllText(hook).Trim() : "";
        Check("reply posted to the webhook: " + got, why == null && got == "/webhook/tv-doorbell-reply-abc {\"reply\":\"Leave it at the door\",\"index\":1}");
        Check("reply: Home Assistant error is reported", ReplySender.Post("http://127.0.0.1:" + port + "/webhook/fail", "x", 0) == "HTTP 500 Internal Server Error");
        Check("reply: nothing listening is reported", ReplySender.Post("http://127.0.0.1:1/api/webhook/x", "x", 0) == "connection refused");
        Check("reply: https refused", ReplySender.Post("https://ha/api/webhook/x", "x", 0).Contains("https is not supported"));
        var lm = Layout.Compute(1920, 1080, 55, 24, 4.0 / 3, "top-right", 48, 0, 0, 2);
        var l0 = Layout.Compute(1920, 1080, 55, 24, 4.0 / 3, "top-right", 48, 0, 0, 0);
        Console.WriteLine("    layout 24\" with 2 replies: window " + lm.Window + " picture " + lm.Video.W + "x" + lm.Video.H + " menu " + lm.Menu);
        Check("menu: the window grows under the picture, the picture keeps its size", lm.Video.W == l0.Video.W && lm.Video.H == l0.Video.H &&
            lm.Window.H == l0.Window.H + Layout.MenuHeight1080(2) && lm.Menu.Y == lm.Video.Y + lm.Video.H && lm.Window.Y == 48);
        var lb2 = Layout.Compute(1920, 1080, 55, 24, 4.0 / 3, "bottom-right", 48, 0, 0, 2);
        Check("menu: a bottom corner keeps the whole window on screen", lb2.Window.Y + lb2.Window.H == 1080 - 48);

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
