using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace VetroOvpn
{
    /// <summary>
    /// A message in the top right corner of the TV, over whatever is on screen (HDMI inputs included). With SECONDS it fades
    /// away by itself; with 0 it stays until OK or Return is pressed on the remote, or it is clicked. The window and the way it
    /// takes the two keys are those of the doorbell-pip Shard (matt8111-vetro-shards) and Vetro's launcher
    /// (andrearicci93/vetro, dock/, MIT): an EFL notification window at the top level that never takes the focus.
    ///   toast ok|off TITLE TEXT SECONDS [PID_FILE]
    /// </summary>
    static class Toast
    {
        const string Elm = "libelementary.so.1", Evas = "libevas.so.1", Ecore = "libecore.so.1", C = "libc.so.6";
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate byte Tick(IntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Event(IntPtr data, IntPtr evas, IntPtr o, IntPtr info);
        // The modifiers are unsigned long long; the mode is a bit of Elm_Win_Keygrab_Mode (topmost: 1 << 9).
        [DllImport(Elm)] [return: MarshalAs(UnmanagedType.U1)] static extern bool elm_win_keygrab_set(IntPtr win, string key, ulong mods, ulong notMods, int priority, int mode);
        [DllImport(Elm)] [return: MarshalAs(UnmanagedType.U1)] static extern bool elm_win_keygrab_unset(IntPtr win, string key, ulong mods, ulong notMods);
        [DllImport(Elm)] static extern void elm_win_activate(IntPtr win);
        [DllImport(Evas)] static extern void evas_object_event_callback_add(IntPtr o, int type, Event f, IntPtr data);
        [DllImport(Evas)] static extern void evas_object_focus_set(IntPtr o, [MarshalAs(UnmanagedType.U1)] bool on);
        [DllImport(Evas)] [return: MarshalAs(UnmanagedType.U1)] static extern bool evas_object_key_grab(IntPtr o, string key, ulong mods, ulong notMods, [MarshalAs(UnmanagedType.U1)] bool exclusive);
        [DllImport(Evas)] static extern void evas_object_key_ungrab(IntPtr o, string key, ulong mods, ulong notMods);
        [DllImport(Elm)] static extern int elm_init(int argc, IntPtr argv);
        [DllImport(Elm)] static extern void elm_run();
        [DllImport(Elm)] static extern IntPtr elm_win_add(IntPtr parent, string name, int type);
        [DllImport(Elm)] static extern void elm_win_title_set(IntPtr win, string title);
        [DllImport(Elm)] static extern void elm_win_alpha_set(IntPtr win, [MarshalAs(UnmanagedType.U1)] bool on);
        [DllImport(Elm)] static extern void elm_win_borderless_set(IntPtr win, [MarshalAs(UnmanagedType.U1)] bool on);
        [DllImport(Elm)] static extern void elm_win_prop_focus_skip_set(IntPtr win, [MarshalAs(UnmanagedType.U1)] bool on);
        [DllImport(Elm)] static extern void elm_win_layer_set(IntPtr win, int layer);
        [DllImport(Elm)] static extern int elm_win_aux_hint_add(IntPtr win, string hint, string val);
        [DllImport(Evas)] static extern IntPtr evas_object_evas_get(IntPtr o);
        [DllImport(Evas)] static extern void evas_object_move(IntPtr o, int x, int y);
        [DllImport(Evas)] static extern void evas_object_resize(IntPtr o, int w, int h);
        [DllImport(Evas)] static extern void evas_object_show(IntPtr o);
        [DllImport(Evas)] static extern void evas_object_color_set(IntPtr o, int r, int g, int b, int a);
        [DllImport(Evas)] static extern void evas_object_pass_events_set(IntPtr o, [MarshalAs(UnmanagedType.U1)] bool on);
        [DllImport(Evas)] static extern IntPtr evas_object_image_add(IntPtr evas);
        [DllImport(Evas)] static extern void evas_object_image_filled_set(IntPtr o, [MarshalAs(UnmanagedType.U1)] bool on);
        [DllImport(Evas)] static extern void evas_object_image_size_set(IntPtr o, int w, int h);
        [DllImport(Evas)] static extern int evas_object_image_stride_get(IntPtr o);
        [DllImport(Evas)] static extern IntPtr evas_object_image_data_get(IntPtr o, [MarshalAs(UnmanagedType.U1)] bool forWriting);
        [DllImport(Evas)] static extern void evas_object_image_data_set(IntPtr o, IntPtr data);
        [DllImport(Evas)] static extern void evas_object_image_data_update_add(IntPtr o, int x, int y, int w, int h);
        [DllImport(Evas)] static extern void evas_object_image_alpha_set(IntPtr o, [MarshalAs(UnmanagedType.U1)] bool on);
        [DllImport(Evas)] static extern IntPtr evas_object_text_add(IntPtr evas);
        [DllImport(Evas)] static extern void evas_object_text_font_set(IntPtr o, string font, int size);
        [DllImport(Evas)] static extern void evas_object_text_text_set(IntPtr o, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
        [DllImport(Evas)] static extern int evas_object_text_horiz_advance_get(IntPtr o);
        [DllImport(Evas)] static extern int evas_object_text_vert_advance_get(IntPtr o);
        [DllImport(Ecore)] static extern IntPtr ecore_timer_add(double seconds, Tick f, IntPtr data);
        [DllImport("libcapi-ui-efl-util.so.0")] static extern int efl_util_set_notification_window_level(IntPtr win, int level);
        [DllImport(C)] static extern int setenv(string name, string value, int overwrite);
        [DllImport(C)] static extern void _exit(int code);
        // Tests only, on a desktop: reads the window's pixels.
        [DllImport("libecore_evas.so.1")] static extern IntPtr ecore_evas_ecore_evas_get(IntPtr evas);
        [DllImport("libecore_evas.so.1")] static extern IntPtr ecore_evas_buffer_pixels_get(IntPtr ee);

        const int Body = 0x10161F, Pad = 28, TextX = 78, Radius = 24;
        static IntPtr win, back, dot, title, text, hint;
        static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        static double seconds; static int accent, width, height;
        // Kept in fields so that they are never collected while EFL holds them.
        static readonly Tick tick = OnTick;
        static readonly Event keyDown = OnKeyDown, keyUp = OnKeyUp, press = OnPress;
        static readonly string[] Keys = { "Return", "KP_Enter", "XF86Back" };             // OK, and the remote's Return
        static bool stays, taken; static double pressed = -1, shown = -1; static int moved;
        static readonly bool desktop = Environment.GetEnvironmentVariable("VETRO_OVPN_DESKTOP") == "1";    // tests only

        public static int Show(string[] a)
        {
            if (a.Length < 4) return 2;
            accent = a[1] == "ok" ? 0x4CC38A : 0xFF5C5C;
            seconds = a.Length > 4 ? double.Parse(a[4], CultureInfo.InvariantCulture) : 12;
            stays = seconds <= 0;
            if (stays) seconds = double.MaxValue;
            if (a.Length > 5) try { File.WriteAllText(a[5], System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture)); } catch (IOException) { }
            if (!desktop && Environment.GetEnvironmentVariable("VETRO_OVPN_SNAPSHOT") == null) Screen();
            elm_init(0, IntPtr.Zero);
            win = elm_win_add(IntPtr.Zero, "vetro-openvpn", 12);  // ELM_WIN_NOTIFICATION
            if (win == IntPtr.Zero) return 3;
            elm_win_title_set(win, "vetro-openvpn");
            elm_win_alpha_set(win, true);
            elm_win_borderless_set(win, true);
            elm_win_prop_focus_skip_set(win, true);
            try { efl_util_set_notification_window_level(win, 40); } catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException) { }
            elm_win_layer_set(win, 900);
            try { elm_win_aux_hint_add(win, "wm.policy.win.user.geometry", "1"); elm_win_aux_hint_add(win, "wm.comp.win.effect.enable", "0"); } catch (EntryPointNotFoundException) { }

            IntPtr evas = evas_object_evas_get(win);
            back = evas_object_image_add(evas);
            dot = Image(evas, 22, 22, 11, 0xFFFFFF, 1, 0);
            title = Text(evas, 30, a[2]); text = Text(evas, 23, a[3]); hint = stays ? Text(evas, 20, "Press OK to dismiss") : IntPtr.Zero;
            int tw = Math.Max(evas_object_text_horiz_advance_get(title), evas_object_text_horiz_advance_get(text));
            int h1 = evas_object_text_vert_advance_get(title), h2 = evas_object_text_vert_advance_get(text);
            width = Math.Min(1100, TextX + tw + Pad + 6); int h3 = stays ? evas_object_text_vert_advance_get(hint) + 12 : 0;
            height = Pad + h1 + 4 + h2 + h3 + Pad;
            Fill(back, width, height, Radius, Body, 0.95, 0.22);
            evas_object_move(dot, Pad + 6, Pad + (h1 - 22) / 2 + 2);
            evas_object_move(title, TextX, Pad); evas_object_move(text, TextX, Pad + h1 + 4); if (stays) evas_object_move(hint, TextX, Pad + h1 + 4 + h2 + 12);
            // Laid out for 1920x1080, which is what the TV's compositor works in on a 4K panel too.
            evas_object_move(win, Left, 48);
            evas_object_resize(win, width, height);
            Fade(0);
            evas_object_show(win);
            if (stays) TakeKeys();
            ecore_timer_add(1.0 / 60, tick, IntPtr.Zero);
            elm_run();
            return 0;
        }

        static int Left { get { return 1920 - 48 - width; } }

        /// <summary>
        /// Only while a message waits to be dismissed, OK and Return go to it instead of the app underneath. If the TV gives it
        /// neither key, it must not stay for ever: it goes after a minute.
        /// </summary>
        static void TakeKeys()
        {
            evas_object_event_callback_add(win, 10, keyDown, IntPtr.Zero); evas_object_event_callback_add(win, 11, keyUp, IntPtr.Zero);   // EVAS_CALLBACK_KEY_DOWN, KEY_UP
            evas_object_pass_events_set(back, false); evas_object_event_callback_add(back, 3, press, IntPtr.Zero);                         // EVAS_CALLBACK_MOUSE_UP
            foreach (var k in Keys)
            {
                evas_object_key_grab(win, k, 0, 0, true);
                try { taken |= elm_win_keygrab_set(win, k, 0, 0, 0, 512); } catch (EntryPointNotFoundException) { }
            }
            if (desktop) { taken = true; elm_win_prop_focus_skip_set(win, false); elm_win_activate(win); evas_object_focus_set(win, true); }
            if (!taken) seconds = clock.Elapsed.TotalSeconds + 60;
        }

        // Closed when the key comes up, not when it goes down: the rest of the press would go to the app underneath.
        static string KeyOf(IntPtr info) { return Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(info)); }                     // both events start with the key's name
        static void OnKeyDown(IntPtr d, IntPtr e, IntPtr o, IntPtr info) { try { if (pressed < 0 && Array.IndexOf(Keys, KeyOf(info)) >= 0) pressed = clock.Elapsed.TotalSeconds; } catch (Exception x) { Console.Error.WriteLine(x.Message); } }
        static void OnKeyUp(IntPtr d, IntPtr e, IntPtr o, IntPtr info) { try { if (pressed >= 0 && Array.IndexOf(Keys, KeyOf(info)) >= 0) Dismiss(); } catch (Exception x) { Console.Error.WriteLine(x.Message); } }
        static void OnPress(IntPtr d, IntPtr e, IntPtr o, IntPtr info) { Dismiss(); }

        static void Dismiss()
        {
            if (!stays) return;
            stays = false; pressed = -1;
            foreach (var k in Keys) { try { elm_win_keygrab_unset(win, k, 0, 0); } catch (EntryPointNotFoundException) { } evas_object_key_ungrab(win, k, 0, 0); }
            seconds = clock.Elapsed.TotalSeconds + 0.35;
        }

        static byte OnTick(IntPtr data)
        {
            try
            {
                if (stays)
                {
                    double now = clock.Elapsed.TotalSeconds;
                    if (pressed >= 0 && now - pressed > 1.5) Dismiss();                    // the release never came
                    // A still picture is hard on an OLED panel: it wanders by a few pixels, once a minute.
                    int step = (int)(now / 60);
                    if (step != moved) { moved = step; int k = step % 8; evas_object_move(win, Left - 3 * (k < 4 ? k : 8 - k), 48 + 3 * ((step / 2) % 4)); }
                }
                double t = clock.Elapsed.TotalSeconds, a = Math.Min(t / 0.25, (seconds - t) / 0.35);
                if (t >= seconds) { _exit(0); return 0; }
                a = Math.Max(0, Math.Min(1, a));
                if (a != shown) Fade(shown = a);                                          // nothing is redrawn while it just stands there
                string shot = Environment.GetEnvironmentVariable("VETRO_OVPN_SNAPSHOT");
                if (shot != null && t > 1) { Snapshot(shot); _exit(0); }
            }
            catch (Exception e) { Console.Error.WriteLine(e.Message); _exit(1); }
            return 1;
        }

        static void Fade(double a) { Tint(back, 0xFFFFFF, a); Tint(dot, accent, a); Tint(title, 0xFFFFFF, a); Tint(text, 0xFFFFFF, 0.78 * a); if (hint != IntPtr.Zero) Tint(hint, 0x8FBAFF, a); }

        /// <summary>EFL's colours are premultiplied by the alpha.</summary>
        static void Tint(IntPtr o, int rgb, double alpha)
        {
            int a = (int)Math.Round(alpha * 255);
            evas_object_color_set(o, (rgb >> 16 & 255) * a / 255, (rgb >> 8 & 255) * a / 255, (rgb & 255) * a / 255, a);
        }

        static IntPtr Text(IntPtr evas, int size, string s)
        {
            IntPtr t = evas_object_text_add(evas);
            evas_object_text_font_set(t, "SamsungOneUI 500", size);
            evas_object_text_text_set(t, s);
            evas_object_pass_events_set(t, true);
            evas_object_show(t);
            return t;
        }

        static IntPtr Image(IntPtr evas, int w, int h, int radius, int rgb, double alpha, double rim) { IntPtr i = evas_object_image_add(evas); Fill(i, w, h, radius, rgb, alpha, rim); return i; }

        /// <summary>A rounded rectangle with a thin light rim.</summary>
        static void Fill(IntPtr img, int w, int h, int radius, int rgb, double alpha, double rim)
        {
            evas_object_image_alpha_set(img, true);
            evas_object_image_size_set(img, w, h);
            IntPtr data = evas_object_image_data_get(img, true);
            if (data != IntPtr.Zero)
            {
                int stride = Math.Max(evas_object_image_stride_get(img), w * 4);
                var row = new int[w];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        double qx = Math.Abs(x + 0.5 - w / 2.0) - (w / 2.0 - radius), qy = Math.Abs(y + 0.5 - h / 2.0) - (h / 2.0 - radius);
                        double ox = Math.Max(qx, 0), oy = Math.Max(qy, 0), d = Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - radius;
                        double cover = Math.Max(0, Math.Min(1, 0.5 - d)), edge = rim * Math.Max(0, Math.Min(1, 2 + d));
                        double a = (alpha + (1 - alpha) * edge) * cover;
                        int R = Mix(rgb >> 16 & 255, edge), G = Mix(rgb >> 8 & 255, edge), B = Mix(rgb & 255, edge);
                        row[x] = (int)Math.Round(a * 255) << 24 | (int)(R * a) << 16 | (int)(G * a) << 8 | (int)(B * a);
                    }
                    Marshal.Copy(row, 0, IntPtr.Add(data, y * stride), w);
                }
                evas_object_image_data_set(img, data);
                evas_object_image_data_update_add(img, 0, 0, w, h);
            }
            evas_object_image_filled_set(img, true);
            evas_object_resize(img, w, h);
            evas_object_pass_events_set(img, true);
            evas_object_show(img);
        }

        static int Mix(int c, double white) { return (int)(c + (255 - c) * white); }

        /// <summary>The environment Vetro's launcher gives EFL (dock/src/Program.cs), set in libc, where EFL reads it.</summary>
        static void Screen()
        {
            bool egl = Directory.Exists("/dev/dri");
            string display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "wayland-0", run = "/run";
            foreach (var d in new[] { Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"), "/run/user/0", "/run", "/run/user/5001" })
                if (!string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, display))) { run = d; break; }
            setenv("ELM_ENGINE", "gl", 1);
            setenv("ECORE_EVAS_ENGINE", egl ? "wayland_egl" : "wayland_shm", 1);
            setenv("XDG_RUNTIME_DIR", run, 1); setenv("WAYLAND_DISPLAY", display, 1);
            setenv("ELM_PROFILE", "tv", 0); setenv("ELM_DISPLAY", "wl", 0); setenv("EVAS_FONT_DPI", "72", 0);
            if (!egl) return;
            setenv("ELM_ACCEL", "gl", 0); setenv("EVAS_GL_NO_BLACKLIST", "1", 0); setenv("ECORE_EVAS_COMP_NOSYNC", "1", 0);
            setenv("ECORE_VSYNC_DRM_ALL", "1", 0); setenv("ECORE_EVAS_GL_SYNC_DRAW_DONE", "1", 0); setenv("EVAS_GL_PARTIAL_DISABLE", "1", 0);
        }

        static void Snapshot(string path)
        {
            IntPtr px = ecore_evas_buffer_pixels_get(ecore_evas_ecore_evas_get(evas_object_evas_get(win)));
            var b = new byte[width * height * 4];
            Marshal.Copy(px, b, 0, b.Length);                      // BGRA, premultiplied
            File.WriteAllBytes(path, b);
            Console.WriteLine(width + " " + height);
        }
    }
}
