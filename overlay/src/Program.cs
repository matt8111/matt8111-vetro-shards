using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Doorbell.Native;

namespace Doorbell
{
    /// <summary>
    /// The doorbell's picture in a small window over whatever is on screen (HDMI inputs included), for a set time.
    /// The window is made the way Vetro's volume bar is (andrearicci93/vetro, dock/src/Ui/VolumePill.cs, MIT): an EFL
    /// notification window at the top notification level, transparent around its rounded frame, that never takes the focus
    /// or the remote's keys. The doorbell-pip Shard starts it as root and extends it by rewriting the until file.
    /// </summary>
    internal static class Program
    {
        private const int NotificationLevelTop = 40;
        private const int WindowLayer = 900;
        private const int BodyRgb = 0x10161F;
        private const double BodyAlpha = 0.94;
        private const string Font = "SamsungOneUI 500";
        private const double MaxLifetime = 900;   // whatever the until file says
        private const double FadeSeconds = 0.25;

        private static Options _o;
        private static Layout _l;
        private static string _logPath, _pidPath;
        private static readonly Stopwatch Mono = Stopwatch.StartNew();

        private static IntPtr _win, _back, _clip, _video, _shade, _front, _dot, _title, _time, _status, _detail;
        // The reply menu: a row (normal and focused background, label) per reply, and a hint line that turns into the result.
        private static ReplyMenu _menu;
        private static IntPtr[] _rowBg, _rowFocus, _rowText;
        private static IntPtr _hint;
        private static string _hintText;
        private static volatile string _replyResult;
        private static int _shownFocus = -1;
        private static readonly object Sync = new object();
        private static byte[] _pending;
        private static int _seq, _shownSeq, _loadErrors;
        private static volatile string _sourceStatus = "Connecting…";
        private static double _startMono, _firstFrame = -1, _lastFrame = -1, _until, _startEpoch, _ringUntil;
        private static bool _closing, _loadSize = true, _exiting;
        private static double _alpha, _fadeFrom, _fadeTo, _fadeStart;
        private static IntPtr _animator;
        private static readonly Queue<string> Files = new Queue<string>();
        private static string _shownClock, _shownStatus;
        private static FrameSource _src;

        // Return closes the popup (BackKey): grabbed at the top position while the popup is on screen, released when it goes.
        private static readonly BackKey Back = new BackKey();
        private static bool _desktop;

        // Kept in static fields: the GC must never collect a callback that EFL still holds.
        private static readonly Efl.TaskCb FrameCb = OnFrameTick, ClockCb = OnClock, FadeCb = OnFade;
        private static readonly Efl.EvasCb KeyDownCb = OnKeyDown, KeyUpCb = OnKeyUp;

        public static int Main(string[] args)
        {
            try { _o = Options.Parse(args); }
            catch (Exception ex) { Console.Error.WriteLine("vetro-doorbell: " + ex.Message); return 2; }
            try { Directory.CreateDirectory(_o.RunDir); } catch (Exception) { }
            _logPath = _o.LogPath ?? Path.Combine(_o.RunDir, "overlay.log");
            _pidPath = Path.Combine(_o.RunDir, "overlay.pid");
            if (!AcquireInstance()) { Log("a popup is already on screen; the Shard extends it through the until file"); return 0; }
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Cleanup();
            try
            {
                _startMono = Mono.Elapsed.TotalSeconds;
                _startEpoch = Epoch();
                double? u = ReadUntil();
                _until = u.HasValue ? u.Value : _startEpoch + _o.Seconds;
                // VETRO_DOORBELL_DESKTOP=1: leave EFL's environment alone, to look at the window on a desktop (X11) while developing.
                _desktop = Environment.GetEnvironmentVariable("VETRO_DOORBELL_DESKTOP") == "1";
                string engine = _desktop ? "desktop" : SetupEnvironment();
                Log("start pid=" + Libc.getpid() + " uid=" + Libc.getuid() + " engine=" + engine + " source=" + Redact(_o.Url) +
                    " closes in " + Math.Round(_until - _startEpoch) + " s");

                Efl.elm_init(0, IntPtr.Zero);
                _win = Efl.elm_win_add(IntPtr.Zero, "vetro-doorbell", Efl.ElmWinNotification);
                if (_win == IntPtr.Zero) { Log("elm_win_add failed"); return 3; }
                int sx, sy, sw, sh;
                Efl.elm_win_screen_size_get(_win, out sx, out sy, out sw, out sh);
                // Like Vetro's launcher, lay out for 1920x1080 unless told otherwise: its authors found the compositor working in
                // 1920x1080 on a 4K panel, so what the TV reports is only logged. --screen reported uses it (when it looks sane).
                int lw = 1920, lh = 1080;
                if (_o.ScreenW > 0) { lw = _o.ScreenW; lh = _o.ScreenH; }
                else if (_o.UseReported && sw >= 1280 && sh >= 720 && sw <= 7680 && sh <= 4320) { lw = sw; lh = sh; }
                Log("screen reported " + sw + "x" + sh + ", layout " + lw + "x" + lh);
                sw = lw; sh = lh;
                int rows = _o.Replies.Count > 0 && !string.IsNullOrEmpty(_o.ReplyUrl) ? _o.Replies.Count : 0;
                if (_o.Replies.Count > 0 && rows == 0) Log("replies given without --reply-url: no menu");
                _menu = new ReplyMenu(rows);
                _l = Layout.Compute(sw, sh, _o.TvInches, _o.Inches, _o.Aspect, _o.Corner, _o.Margin, _o.NudgeX, _o.NudgeY, rows);
                Log("window " + _l.Window + ", picture " + _l.Video.W + "x" + _l.Video.H + " (" + _o.Inches + "\" on a " + _o.TvInches +
                    "\" screen, " + _l.PxPerInch.ToString("0.0", CultureInfo.InvariantCulture) + " px per inch)");

                Efl.elm_win_title_set(_win, "vetro-doorbell");
                Efl.elm_win_alpha_set(_win, true);
                Efl.elm_win_borderless_set(_win, true);
                Efl.elm_win_prop_focus_skip_set(_win, true);
                int level;
                try { level = Efl.efl_util_set_notification_window_level(_win, NotificationLevelTop); }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { level = -1; }
                Efl.elm_win_layer_set(_win, WindowLayer);
                // Without the geometry hint Tizen's compositor may ignore where a notification window asks to be (Vetro's note).
                // Tizen-only calls: missing on a desktop EFL, where the window is only looked at during development.
                try
                {
                    Efl.elm_win_aux_hint_add(_win, "wm.policy.win.user.geometry", "1");
                    Efl.elm_win_aux_hint_add(_win, "wm.comp.win.effect.enable", "0");
                }
                catch (EntryPointNotFoundException) { Log("no aux hints (not a Tizen EFL)"); }
                Efl.evas_object_move(_win, _l.Window.X, _l.Window.Y);
                Efl.evas_object_resize(_win, _l.Window.W, _l.Window.H);
                if (level != 0) Log("notification level not set (" + level + "): the window may stay under full-screen apps");

                Build();
                Apply(0);
                Efl.evas_object_show(_win);
                GrabKeys();
                Fade(1);
                _ringUntil = _until;
                Chime.PlayAsync(_o.ChimeVolume, _o.RunDir, Log);
                Efl.ecore_timer_add(0.04, FrameCb, IntPtr.Zero);
                Efl.ecore_timer_add(0.25, ClockCb, IntPtr.Zero);
                OnClock(IntPtr.Zero);

                try
                {
                    _src = new FrameSource(_o.Url, _o.IntervalMs, OnFrame, s => { _sourceStatus = s; }, Log);
                    _src.Start();
                }
                catch (Exception ex) { _sourceStatus = "No picture: " + ex.Message; Log("source: " + ex.Message); }

                Efl.elm_run();
                return 0;
            }
            catch (Exception ex) { Log("failed: " + ex); return 1; }
        }

        // ---------- the window's contents ----------

        private static void Build()
        {
            IntPtr evas = Efl.evas_object_evas_get(_win);
            int w = _l.Window.W, h = _l.Window.H;
            Rect v = _l.Video;
            double s = _l.Scale;

            _back = Generated(evas, 0, 0, w, h, Paint.Filled(w, h, _l.Radius, BodyRgb, BodyAlpha));

            // Everything of the picture is clipped to its box: the camera's picture in "cover" mode overflows it.
            _clip = Efl.evas_object_rectangle_add(evas);
            Efl.evas_object_color_set(_clip, 255, 255, 255, 255);
            Efl.evas_object_move(_clip, v.X, v.Y);
            Efl.evas_object_resize(_clip, v.W, v.H);
            Efl.evas_object_pass_events_set(_clip, true);
            Efl.evas_object_show(_clip);

            _video = Efl.evas_object_image_add(evas);
            Efl.evas_object_image_filled_set(_video, true);
            Efl.evas_object_image_smooth_scale_set(_video, true);
            Efl.evas_object_image_scale_hint_set(_video, Efl.EvasImageScaleHintDynamic);
            Efl.evas_object_pass_events_set(_video, true);
            Efl.evas_object_clip_set(_video, _clip);
            Efl.evas_object_move(_video, v.X, v.Y);
            Efl.evas_object_resize(_video, v.W, v.H);

            int shadeH = Math.Max(8, (int)Math.Round(v.H * 0.34));
            _shade = Generated(evas, v.X, v.Y + v.H - shadeH, v.W, shadeH, Paint.Shade(v.W, shadeH, 0.72));
            Efl.evas_object_clip_set(_shade, _clip);

            _front = Generated(evas, 0, 0, w, h, Paint.Frame(w, h, _l.Radius, v, Math.Max(0, _l.Radius - _l.Pad), BodyRgb, BodyAlpha,
                Math.Max(1.0, 1.5 * s), 0xFFFFFF, 0.24));

            int d = Math.Max(6, (int)Math.Round(9 * s));
            _dot = Generated(evas, 0, 0, d, d, Paint.Filled(d, d, d, 0xFF4D4F, 1.0));
            _title = Text(evas, Math.Max(10, (int)Math.Round(16 * s)), _o.Title);
            _time = Text(evas, Math.Max(10, (int)Math.Round(16 * s)), Paint.Clock(_until - _startEpoch));
            _status = Text(evas, Math.Max(10, (int)Math.Round(15 * s)), _sourceStatus);
            _detail = Text(evas, Math.Max(9, (int)Math.Round(12 * s)), "");
            PlaceCaption();
            PlaceStatus();
            BuildMenu(evas);
        }

        private static void BuildMenu(IntPtr evas)
        {
            int n = _menu.Count;
            if (n == 0) return;
            Rect m = _l.Menu;
            double s = _l.Scale;
            int rowH = (int)Math.Round(38 * s), gap = (int)Math.Round(6 * s), top = m.Y + (int)Math.Round(10 * s);
            int inset = (int)Math.Round(6 * s), w = Math.Max(20, m.W - 2 * inset), r = rowH / 2;
            _rowBg = new IntPtr[n]; _rowFocus = new IntPtr[n]; _rowText = new IntPtr[n];
            int size = Math.Max(10, (int)Math.Round(17 * s));
            for (int i = 0; i < n; i++)
            {
                int y = top + i * (rowH + gap);
                _rowBg[i] = Generated(evas, m.X + inset, y, w, rowH, Paint.Filled(w, rowH, r, 0xFFFFFF, 0.10));
                _rowFocus[i] = Generated(evas, m.X + inset, y, w, rowH, Paint.Filled(w, rowH, r, 0xA5D8FF, 0.96));
                _rowText[i] = Text(evas, size, "");
                Efl.evas_object_text_style_set(_rowText[i], 0);   // EVAS_TEXT_STYLE_PLAIN: no shadow on a solid row
                FitText(_rowText[i], _o.Replies[i], w - 2 * (int)Math.Round(14 * s));
                int th = Efl.evas_object_text_vert_advance_get(_rowText[i]);
                Efl.evas_object_move(_rowText[i], m.X + inset + (int)Math.Round(14 * s), y + (rowH - th) / 2);
            }
            _hint = Text(evas, Math.Max(9, (int)Math.Round(13 * s)), "");
            SetHint("Up/Down to choose, OK to send");
            RefreshMenu();
        }

        private static void SetHint(string text)
        {
            if (_hint == IntPtr.Zero || text == _hintText) return;
            _hintText = text;
            Rect m = _l.Menu;
            double s = _l.Scale;
            FitText(_hint, text, m.W - 2 * (int)Math.Round(10 * s));
            int th = Efl.evas_object_text_vert_advance_get(_hint);
            Efl.evas_object_move(_hint, m.X + (int)Math.Round(10 * s), m.Y + m.H - th - (int)Math.Round(6 * s));
        }

        /// <summary>Shows the focused row; the colours themselves are set by Apply (they follow the fade).</summary>
        private static void RefreshMenu()
        {
            if (_menu == null || _menu.Count == 0 || _shownFocus == _menu.Focus) return;
            _shownFocus = _menu.Focus;
            for (int i = 0; i < _menu.Count; i++)
            {
                if (i == _menu.Focus) { Efl.evas_object_show(_rowFocus[i]); Efl.evas_object_hide(_rowBg[i]); }
                else { Efl.evas_object_hide(_rowFocus[i]); Efl.evas_object_show(_rowBg[i]); }
            }
            Apply(_alpha);
        }

        private static void SendReply(int index)
        {
            string label = _o.Replies[index], url = _o.ReplyUrl;
            SetHint("Sending \u201c" + label + "\u201d\u2026");
            Log("reply " + (index + 1) + " chosen: " + label);
            var t = new System.Threading.Thread(() =>
            {
                string why = ReplySender.Post(url, label, index);
                Log(why == null ? "reply sent to Home Assistant" : "reply not sent: " + why);
                _replyResult = why == null ? "Sent: " + label : "Not sent: " + why;
            }) { IsBackground = true, Name = "doorbell-reply" };
            t.Start();
        }

        private static IntPtr Generated(IntPtr evas, int x, int y, int w, int h, uint[] px)
        {
            IntPtr img = Efl.evas_object_image_add(evas);
            Efl.evas_object_image_alpha_set(img, true);
            Efl.evas_object_image_size_set(img, w, h);
            IntPtr data = Efl.evas_object_image_data_get(img, true);
            if (data != IntPtr.Zero)
            {
                int stride = Math.Max(Efl.evas_object_image_stride_get(img), w * 4);
                var row = new int[w];
                for (int j = 0; j < h; j++)
                {
                    Buffer.BlockCopy(px, j * w * 4, row, 0, w * 4);
                    Marshal.Copy(row, 0, IntPtr.Add(data, j * stride), w);
                }
                Efl.evas_object_image_data_set(img, data);
                Efl.evas_object_image_data_update_add(img, 0, 0, w, h);
            }
            else Log("no pixel buffer for a " + w + "x" + h + " image");
            Efl.evas_object_image_filled_set(img, true);
            Efl.evas_object_move(img, x, y);
            Efl.evas_object_resize(img, w, h);
            Efl.evas_object_pass_events_set(img, true);
            Efl.evas_object_show(img);
            return img;
        }

        private static IntPtr Text(IntPtr evas, int size, string text)
        {
            IntPtr t = Efl.evas_object_text_add(evas);
            Efl.evas_object_text_font_set(t, Font, size);
            Efl.evas_object_text_style_set(t, Efl.EvasTextStyleSoftShadow);
            Efl.evas_object_text_shadow_color_set(t, 0, 0, 0, 150);
            Efl.evas_object_text_text_set(t, text ?? "");
            Efl.evas_object_pass_events_set(t, true);
            Efl.evas_object_show(t);
            return t;
        }

        private static void PlaceCaption()
        {
            Rect v = _l.Video;
            double s = _l.Scale;
            int m = (int)Math.Round(9 * s);
            int tw = Efl.evas_object_text_horiz_advance_get(_time), th = Efl.evas_object_text_vert_advance_get(_time);
            int baseY = v.Y + v.H - m - th;
            Efl.evas_object_move(_time, v.X + v.W - m - tw, baseY);
            int d = Math.Max(6, (int)Math.Round(9 * s));
            Efl.evas_object_move(_dot, v.X + m, baseY + (th - d) / 2);
            int tx = v.X + m + d + (int)Math.Round(6 * s);
            Efl.evas_object_move(_title, tx, baseY);
            // A title too long for the space next to the clock is left out rather than drawn over it.
            int room = v.X + v.W - m - tw - (int)Math.Round(8 * s) - tx;
            if (Efl.evas_object_text_horiz_advance_get(_title) > room) Efl.evas_object_hide(_title); else Efl.evas_object_show(_title);
        }

        /// <summary>The status in the middle of the picture: a short headline ("No picture") and, under it, the reason, both cut to
        /// the picture's width.</summary>
        private static void PlaceStatus()
        {
            Rect v = _l.Video;
            int room = v.W - (int)Math.Round(20 * _l.Scale);
            string msg = _shownStatus ?? "";
            int colon = msg.IndexOf(": ", StringComparison.Ordinal);
            string head = colon > 0 ? msg.Substring(0, colon) : msg, detail = colon > 0 ? msg.Substring(colon + 2) : "";
            FitText(_status, head, room);
            FitText(_detail, detail, room);
            int w1 = Efl.evas_object_text_horiz_advance_get(_status), h1 = Efl.evas_object_text_vert_advance_get(_status);
            int w2 = Efl.evas_object_text_horiz_advance_get(_detail), h2 = detail.Length > 0 ? Efl.evas_object_text_vert_advance_get(_detail) : 0;
            int top = v.Y + (v.H - h1 - h2) / 2 - (int)Math.Round(10 * _l.Scale);
            Efl.evas_object_move(_status, v.X + (v.W - w1) / 2, top);
            Efl.evas_object_move(_detail, v.X + (v.W - w2) / 2, top + h1);
        }

        private static void FitText(IntPtr t, string text, int room)
        {
            Efl.evas_object_text_text_set(t, text);
            if (room <= 0 || Efl.evas_object_text_horiz_advance_get(t) <= room) return;
            int lo = 0, hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                Efl.evas_object_text_text_set(t, text.Substring(0, mid).TrimEnd() + "\u2026");
                if (Efl.evas_object_text_horiz_advance_get(t) <= room) lo = mid; else hi = mid - 1;
            }
            Efl.evas_object_text_text_set(t, text.Substring(0, lo).TrimEnd() + "\u2026");
        }

        private static void Apply(double a)
        {
            Tint(_back, 0xFFFFFF, a);
            Tint(_clip, 0xFFFFFF, a);
            Tint(_front, 0xFFFFFF, a);
            bool blink = ((int)(Mono.Elapsed.TotalSeconds * 1.6)) % 2 == 0;
            Tint(_dot, 0xFFFFFF, (blink ? 1.0 : 0.35) * a);
            Tint(_title, 0xFFFFFF, 0.96 * a);
            Tint(_time, 0xFFFFFF, 0.85 * a);
            Tint(_status, 0xFFFFFF, 0.92 * a);
            if (_menu != null && _menu.Count > 0)
            {
                for (int i = 0; i < _menu.Count; i++)
                {
                    Tint(_rowBg[i], 0xFFFFFF, a);
                    Tint(_rowFocus[i], 0xFFFFFF, a);
                    Tint(_rowText[i], i == _menu.Focus ? 0x10161F : 0xFFFFFF, (i == _menu.Focus ? 1.0 : 0.9) * a);
                }
                Tint(_hint, 0xFFFFFF, 0.7 * a);
            }
            Tint(_detail, 0xFFFFFF, 0.7 * a);
        }

        /// <summary>EFL colours are premultiplied: each channel is scaled by the alpha.</summary>
        private static void Tint(IntPtr obj, int rgb, double alpha)
        {
            if (obj == IntPtr.Zero) return;
            int a = (int)Math.Round(Math.Max(0, Math.Min(1, alpha)) * 255);
            Efl.evas_object_color_set(obj, ((rgb >> 16) & 255) * a / 255, ((rgb >> 8) & 255) * a / 255, (rgb & 255) * a / 255, a);
        }

        // ---------- pictures ----------

        /// <summary>From the reader thread: only the newest picture is kept.</summary>
        private static void OnFrame(byte[] jpeg)
        {
            lock (Sync) { _pending = jpeg; _seq++; }
        }

        private static byte OnFrameTick(IntPtr data)
        {
            try
            {
                byte[] f; int seq;
                lock (Sync) { f = _pending; seq = _seq; _pending = null; }
                if (f == null || seq == _shownSeq || _closing) return 1;
                _shownSeq = seq;
                // Evas reads pictures from files; each frame gets its own name, and the last few stay until the screen has used them.
                string p = Path.Combine(_o.RunDir, "frame-" + seq + ".jpg");
                File.WriteAllBytes(p, f);
                Rect v = _l.Video;
                if (_loadSize)
                {
                    try { Efl.evas_object_image_load_size_set(_video, v.W, v.H); }
                    catch (EntryPointNotFoundException) { _loadSize = false; Log("evas_object_image_load_size_set missing: frames are decoded at full size"); }
                }
                Efl.evas_object_image_file_set(_video, p, null);
                int err = Efl.evas_object_image_load_error_get(_video);
                if (err != Efl.EvasLoadErrorNone)
                {
                    _loadErrors++;
                    if (_loadErrors <= 3 || _loadErrors % 50 == 0) Log("picture " + seq + " not shown: load error " + err + " (" + f.Length + " bytes)");
                    TryDelete(p);
                    return 1;
                }
                Files.Enqueue(p);
                while (Files.Count > 4) TryDelete(Files.Dequeue());
                int iw, ih;
                Efl.evas_object_image_size_get(_video, out iw, out ih);
                Rect r = Layout.Fit(iw, ih, v, _o.Cover);
                Efl.evas_object_move(_video, r.X, r.Y);
                Efl.evas_object_resize(_video, r.W, r.H);
                Efl.evas_object_show(_video);
                double now = Mono.Elapsed.TotalSeconds;
                if (_firstFrame < 0)
                {
                    _firstFrame = now;
                    Log("first picture after " + (now - _startMono).ToString("0.00", CultureInfo.InvariantCulture) + " s: " + iw + "x" + ih +
                        " decoded, " + f.Length / 1024 + " KB");
                }
                _lastFrame = now;
                UpdateStatus();
            }
            catch (Exception ex) { Log("frame: " + ex.Message); }
            return 1;
        }

        private static void UpdateStatus()
        {
            double now = Mono.Elapsed.TotalSeconds;
            string msg = null;
            if (_firstFrame < 0) msg = _sourceStatus;
            else if (now - _lastFrame > 4) msg = _sourceStatus.StartsWith("No picture") ? _sourceStatus : "Reconnecting…";
            if (msg == _shownStatus) return;
            _shownStatus = msg;
            if (msg == null) { Efl.evas_object_hide(_status); Efl.evas_object_hide(_detail); return; }
            PlaceStatus();
            Efl.evas_object_show(_status);
            Efl.evas_object_show(_detail);
        }

        // ---------- the remote's Return key ----------

        /// <summary>As Vetro's number pad does: the window keeps skipping the focus (the app underneath keeps it) and takes its
        /// keys with a keygrab at the top position, so only this window gets them while it is the topmost one: Return (XF86Back),
        /// and with the reply menu Up, Down and OK too.</summary>
        private static readonly System.Collections.Generic.List<string> Grabbed = new System.Collections.Generic.List<string>();

        private static void GrabKeys()
        {
            var keys = new System.Collections.Generic.List<string>();
            if (_o.BackCloses) keys.Add("XF86Back");
            if (_menu.Count > 0) keys.AddRange(new[] { "Up", "Down", "Return", "KP_Enter" });
            if (keys.Count == 0) return;
            try
            {
                Efl.evas_object_event_callback_add(_win, Efl.EvasCallbackKeyDown, KeyDownCb, IntPtr.Zero);
                Efl.evas_object_event_callback_add(_win, Efl.EvasCallbackKeyUp, KeyUpCb, IntPtr.Zero);
                var refused = new System.Collections.Generic.List<string>();
                foreach (string k in keys)
                {
                    Efl.evas_object_key_grab(_win, k, 0, 0, true);
                    bool ok;
                    try { ok = Efl.elm_win_keygrab_set(_win, k, 0, 0, 0, Efl.ElmWinKeygrabTopmost); }
                    catch (EntryPointNotFoundException) { ok = false; }
                    if (!ok) refused.Add(k);
                    Grabbed.Add(k);
                }
                if (_desktop)
                {
                    // A desktop has no top-position grab: take the focus so the keys reach the window while trying it out.
                    Efl.evas_object_key_grab(_win, "Escape", 0, 0, true);
                    Efl.elm_win_prop_focus_skip_set(_win, false);
                    Efl.elm_win_activate(_win);
                    Efl.evas_object_focus_set(_win, true);
                }
                Log("keys taken while on screen: " + string.Join(", ", keys) + (refused.Count == 0 ? "" : " (not grabbed: " + string.Join(", ", refused) + ")"));
            }
            catch (Exception ex) { Log("keys: " + ex.Message); }
        }

        private static void UngrabKeys()
        {
            foreach (string k in Grabbed)
            {
                try
                {
                    try { Efl.elm_win_keygrab_unset(_win, k, 0, 0); } catch (EntryPointNotFoundException) { }
                    Efl.evas_object_key_ungrab(_win, k, 0, 0);
                }
                catch (Exception ex) { Log("key release: " + ex.Message); }
            }
            Grabbed.Clear();
        }

        private static void OnKeyDown(IntPtr data, IntPtr evas, IntPtr obj, IntPtr eventInfo)
        {
            try
            {
                // Evas_Event_Key_Down starts with `const char *keyname` (as Vetro's launcher reads it).
                string key = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(eventInfo));
                if (_closing) return;
                int send;
                if (_menu.Down(key, Mono.Elapsed.TotalSeconds, out send))
                {
                    RefreshMenu();
                    if (send >= 0) SendReply(send);
                    return;
                }
                if (_o.BackCloses) Back.Down(key, Mono.Elapsed.TotalSeconds);
            }
            catch (Exception ex) { Log("key: " + ex.Message); }
        }

        private static void OnKeyUp(IntPtr data, IntPtr evas, IntPtr obj, IntPtr eventInfo)
        {
            try
            {
                string key = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(eventInfo));
                _menu.Up(key);
                if (Back.Up(key) && !_closing) { Log("closed with Return"); MarkDismissed(); Close(); }
            }
            catch (Exception ex) { Log("key up: " + ex.Message); }
        }

        /// <summary>Tells the Shard the popup was sent away (it shows it in its log): the until file is set to 0.</summary>
        private static void MarkDismissed()
        {
            if (string.IsNullOrEmpty(_o.UntilPath)) return;
            try { File.WriteAllText(_o.UntilPath, "0"); } catch (Exception) { }
        }

        // ---------- time ----------

        private static byte OnClock(IntPtr data)
        {
            try
            {
                double? u = ReadUntil();
                if (u.HasValue) _until = u.Value;
                // The Shard moved the closing time later: the doorbell rang again while the popup was up. Ding-dong again.
                if (u.HasValue && u.Value > _ringUntil + 2 && !_closing) { Log("rang again: open for longer"); Chime.PlayAsync(_o.ChimeVolume, _o.RunDir, Log); }
                if (u.HasValue) _ringUntil = u.Value;
                double now = Epoch(), left = Math.Min(_until, _startEpoch + MaxLifetime) - now;
                if (left <= 0 && !_closing) { Log(u.HasValue && u.Value <= 1 ? "closed by the Shard" : "time is up"); Close(); }
                if (Back.Overdue(Mono.Elapsed.TotalSeconds) && !_closing) { Log("closed with Return (its release did not arrive)"); MarkDismissed(); Close(); }
                string c = Paint.Clock(left);
                if (c != _shownClock) { _shownClock = c; Efl.evas_object_text_text_set(_time, c); PlaceCaption(); }
                UpdateStatus();
                string rr = _replyResult;
                if (rr != null) { _replyResult = null; SetHint(rr); }
                if (_animator == IntPtr.Zero) Apply(_alpha);   // the dot blinks
                Snapshot();
            }
            catch (Exception ex) { Log("clock: " + ex.Message); }
            return 1;
        }

        /// <summary>The until file: Unix time in seconds when the popup closes (0 closes it now). The Shard rewrites it on each ring.</summary>
        private static double? ReadUntil()
        {
            if (string.IsNullOrEmpty(_o.UntilPath)) return null;
            try
            {
                double v;
                string t = File.ReadAllText(_o.UntilPath).Trim();
                if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>Development only: with VETRO_DOORBELL_SNAPSHOT=file.pam and EFL's buffer engine (ELM_DISPLAY=buffer) on a
        /// desktop, writes the window's pixels once, VETRO_DOORBELL_SNAPSHOT_AT seconds after the start (default 2.5).</summary>
        private static bool _snapped;
        private static void Snapshot()
        {
            string path = Environment.GetEnvironmentVariable("VETRO_DOORBELL_SNAPSHOT");
            if (_snapped || string.IsNullOrEmpty(path)) return;
            double at;
            if (!double.TryParse(Environment.GetEnvironmentVariable("VETRO_DOORBELL_SNAPSHOT_AT") ?? "2.5", NumberStyles.Float, CultureInfo.InvariantCulture, out at)) at = 2.5;
            if (Mono.Elapsed.TotalSeconds - _startMono < at) return;
            _snapped = true;
            IntPtr ee = Efl.ecore_evas_ecore_evas_get(Efl.evas_object_evas_get(_win));
            IntPtr px = ee == IntPtr.Zero ? IntPtr.Zero : Efl.ecore_evas_buffer_pixels_get(ee);
            if (px == IntPtr.Zero) { Log("snapshot: no buffer (run with ELM_DISPLAY=buffer)"); return; }
            int w = _l.Window.W, h = _l.Window.H;
            var argb = new int[w * h];
            Marshal.Copy(px, argb, 0, argb.Length);
            var o = new byte[w * h * 4];
            for (int i = 0; i < argb.Length; i++)
            {
                uint c = (uint)argb[i]; int a = (int)(c >> 24);
                Func<int, byte> un = v => (byte)(a == 0 ? 0 : Math.Min(255, v * 255 / a));
                o[i * 4] = un((int)(c >> 16) & 255); o[i * 4 + 1] = un((int)(c >> 8) & 255); o[i * 4 + 2] = un((int)c & 255); o[i * 4 + 3] = (byte)a;
            }
            using (var f = File.Create(path))
            {
                byte[] head = System.Text.Encoding.ASCII.GetBytes("P7\nWIDTH " + w + "\nHEIGHT " + h + "\nDEPTH 4\nMAXVAL 255\nTUPLTYPE RGB_ALPHA\nENDHDR\n");
                f.Write(head, 0, head.Length);
                f.Write(o, 0, o.Length);
            }
            Log("snapshot written: " + path);
        }

        private static void Close()
        {
            _closing = true;
            if (_src != null) _src.Stop();
            Fade(0);
        }

        private static void Fade(double to)
        {
            _fadeFrom = _alpha; _fadeTo = to; _fadeStart = Mono.Elapsed.TotalSeconds;
            // A 60 Hz timer rather than an ecore animator: it ticks the same with or without a display clock.
            if (_animator == IntPtr.Zero) _animator = Efl.ecore_timer_add(1.0 / 60, FadeCb, IntPtr.Zero);
        }

        private static byte OnFade(IntPtr data)
        {
            try
            {
                double t = (Mono.Elapsed.TotalSeconds - _fadeStart) / FadeSeconds;
                if (t >= 1)
                {
                    _alpha = _fadeTo;
                    Apply(_alpha);
                    _animator = IntPtr.Zero;
                    if (_closing && _fadeTo <= 0) Exit();
                    return 0;
                }
                double e = t * t * (3 - 2 * t);
                _alpha = _fadeFrom + (_fadeTo - _fadeFrom) * e;
                Apply(_alpha);
                return 1;
            }
            catch (Exception ex) { Log("fade: " + ex.Message); _animator = IntPtr.Zero; if (_closing) Exit(); return 0; }
        }

        private static void Exit()
        {
            if (_exiting) return;
            _exiting = true;
            UngrabKeys();
            try { Efl.evas_object_hide(_win); } catch (Exception) { }
            Cleanup();
            Log("closed");
            Environment.Exit(0);
        }

        // ---------- process ----------

        private static bool AcquireInstance()
        {
            try
            {
                int other;
                if (File.Exists(_pidPath) && int.TryParse(File.ReadAllText(_pidPath).Trim(), out other) && other != Libc.getpid() &&
                    Libc.kill(other, 0) == 0 && File.ReadAllText("/proc/" + other + "/cmdline").Contains("vetro-doorbell")) return false;
            }
            catch (Exception) { }
            try { File.WriteAllText(_pidPath, Libc.getpid().ToString(CultureInfo.InvariantCulture)); } catch (Exception ex) { Log("pid file: " + ex.Message); }
            return true;
        }

        private static void Cleanup()
        {
            try
            {
                foreach (string f in Directory.GetFiles(_o.RunDir, "frame-*.jpg")) TryDelete(f);
                if (File.Exists(_pidPath) && File.ReadAllText(_pidPath).Trim() == Libc.getpid().ToString(CultureInfo.InvariantCulture)) TryDelete(_pidPath);
            }
            catch (Exception) { }
        }

        private static void TryDelete(string p) { try { File.Delete(p); } catch (Exception) { } }

        /// <summary>The same environment Vetro's launcher sets up for EFL (dock/src/Program.cs SetupEnvironment), through libc's
        /// setenv: on Unix .NET keeps its own copy of the environment and native getenv never sees it.</summary>
        private static string SetupEnvironment()
        {
            string want = (Environment.GetEnvironmentVariable("VETRO_DOORBELL_ENGINE") ?? "").ToLowerInvariant();
            bool egl = want == "egl" || (want != "shm" && Directory.Exists("/dev/dri"));
            Libc.setenv("ELM_ENGINE", "gl", 1);
            Libc.setenv("ECORE_EVAS_ENGINE", egl ? "wayland_egl" : "wayland_shm", 1);
            string uid = Libc.getuid().ToString(CultureInfo.InvariantCulture);
            string display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "wayland-0";
            string runtime = null;
            foreach (string c in new[] { Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), "/run/user/" + uid, "/run", "/run/user/5001" })
                if (!string.IsNullOrEmpty(c) && File.Exists(Path.Combine(c, display))) { runtime = c; break; }
            if (runtime == null) runtime = Directory.Exists("/run/user/" + uid) ? "/run/user/" + uid : "/run";
            Libc.setenv("XDG_RUNTIME_DIR", runtime, 1);
            Libc.setenv("WAYLAND_DISPLAY", "wayland-0", 0);
            Libc.setenv("ELM_PROFILE", "tv", 0);
            Libc.setenv("ELM_DISPLAY", "wl", 0);
            Libc.setenv("EVAS_FONT_DPI", "72", 0);
            if (egl)
            {
                Libc.setenv("ELM_ACCEL", "gl", 0);
                Libc.setenv("EVAS_GL_NO_BLACKLIST", "1", 0);
                Libc.setenv("ECORE_EVAS_COMP_NOSYNC", "1", 0);
                Libc.setenv("ECORE_VSYNC_DRM_ALL", "1", 0);
                Libc.setenv("ECORE_EVAS_GL_SYNC_DRAW_DONE", "1", 0);
                Libc.setenv("EVAS_GL_PARTIAL_DISABLE", "1", 0);
            }
            return egl ? "wayland_egl" : "wayland_shm";
        }

        private static double Epoch() { return (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }

        /// <summary>Passwords out of the log: user:password@ and password=/pwd= values.</summary>
        public static string Redact(string url)
        {
            if (url == null) return "";
            string s = Regex.Replace(url, @"//[^/@]*@", "//***@");
            return Regex.Replace(s, @"((?:password|pwd|pass|token)=)[^&]*", "$1***", RegexOptions.IgnoreCase);
        }

        private static readonly object LogSync = new object();
        public static void Log(string msg)
        {
            if (_logPath == null) return;
            lock (LogSync)
            {
                try
                {
                    var fi = new FileInfo(_logPath);
                    if (fi.Exists && fi.Length > 64 * 1024) { File.Delete(_logPath + ".1"); File.Move(_logPath, _logPath + ".1"); }
                    File.AppendAllText(_logPath, DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + msg + "\n");
                }
                catch (Exception) { }
            }
        }
    }

    internal sealed class Options
    {
        public string Url, Title = "Doorbell", UntilPath, RunDir = "/tmp/vetro-doorbell", LogPath, Corner = "top-right";
        public double Seconds = 80, TvInches = 55, Inches = 8, Aspect = 4.0 / 3.0;
        public int IntervalMs = 250, Margin = 48, NudgeX, NudgeY, ScreenW, ScreenH, ChimeVolume = 70;
        public bool Cover = true, UseReported, BackCloses = true;
        public string ReplyUrl;
        public readonly System.Collections.Generic.List<string> Replies = new System.Collections.Generic.List<string>();

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string k = args[i];
                string v = i + 1 < args.Length ? args[i + 1] : null;
                switch (k)
                {
                    case "--url": o.Url = Need(k, v); i++; break;
                    case "--title": o.Title = Need(k, v); i++; break;
                    case "--until": o.UntilPath = Need(k, v); i++; break;
                    case "--run-dir": o.RunDir = Need(k, v); i++; break;
                    case "--log": o.LogPath = Need(k, v); i++; break;
                    case "--corner": o.Corner = Need(k, v); i++; break;
                    case "--seconds": o.Seconds = Num(k, v, 1, 900); i++; break;
                    case "--tv-inches": o.TvInches = Num(k, v, 10, 150); i++; break;
                    case "--inches": o.Inches = Num(k, v, 2, 150); i++; break;
                    case "--aspect": o.Aspect = Layout.ParseAspect(Need(k, v)); i++; break;
                    case "--interval": o.IntervalMs = (int)Num(k, v, 50, 5000); i++; break;
                    case "--margin": o.Margin = (int)Num(k, v, 0, 400); i++; break;
                    case "--fit": o.Cover = Need(k, v) != "contain"; i++; break;
                    case "--no-back": o.BackCloses = false; break;
                    case "--chime-volume": o.ChimeVolume = (int)Num(k, v, 0, 100); i++; break;
                    case "--reply":
                        if (o.Replies.Count >= 4) throw new ArgumentException("at most 4 replies");
                        o.Replies.Add(Need(k, v)); i++; break;
                    case "--reply-url": o.ReplyUrl = Need(k, v); FrameSource.Check(o.ReplyUrl); i++; break;
                    case "--nudge":
                        {
                            string[] p = Need(k, v).Split(',');
                            if (p.Length != 2 || !int.TryParse(p[0], out o.NudgeX) || !int.TryParse(p[1], out o.NudgeY)) throw new ArgumentException("--nudge wants dx,dy");
                            i++; break;
                        }
                    case "--screen":
                        {
                            if (Need(k, v) == "reported") { o.UseReported = true; i++; break; }
                            string[] p = Need(k, v).Split('x');
                            if (p.Length != 2 || !int.TryParse(p[0], out o.ScreenW) || !int.TryParse(p[1], out o.ScreenH) || o.ScreenW < 320 || o.ScreenH < 240)
                                throw new ArgumentException("--screen wants WIDTHxHEIGHT or reported");
                            i++; break;
                        }
                    default: throw new ArgumentException("unknown option " + k);
                }
            }
            if (string.IsNullOrEmpty(o.Url)) throw new ArgumentException("--url is required");
            return o;
        }

        private static string Need(string k, string v) { if (v == null) throw new ArgumentException(k + " needs a value"); return v; }

        private static double Num(string k, string v, double lo, double hi)
        {
            double d;
            if (!double.TryParse(Need(k, v), NumberStyles.Float, CultureInfo.InvariantCulture, out d) || d < lo || d > hi)
                throw new ArgumentException(k + " must be a number from " + lo + " to " + hi);
            return d;
        }
    }
}
