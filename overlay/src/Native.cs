using System;
using System.Runtime.InteropServices;

namespace Doorbell.Native
{
    /// <summary>
    /// The EFL calls the doorbell window needs. Every one of them is also used by Vetro's launcher
    /// (andrearicci93/vetro, dock/src/Native/Efl.cs), whose author checked them against the TV firmware's
    /// libraries (EFL 1.25), with one exception: evas_object_image_load_size_set, which is optional here
    /// (a missing symbol is caught and the frames are decoded at full size instead).
    /// </summary>
    internal static class Efl
    {
        private const string Elm = "libelementary.so.1";
        private const string Evas = "libevas.so.1";
        private const string Ecore = "libecore.so.1";
        private const string EflUtil = "libcapi-ui-efl-util.so.0";

        public const int ElmWinNotification = 12;
        public const int EvasLoadErrorNone = 0;
        public const int EvasImageScaleHintDynamic = 1;
        public const int EvasTextStyleSoftShadow = 8;
        public const int EvasCallbackKeyDown = 10;
        public const int EvasCallbackKeyUp = 11;
        public const int ElmWinKeygrabTopmost = 512;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate byte TaskCb(IntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate void EvasCb(IntPtr data, IntPtr evas, IntPtr obj, IntPtr eventInfo);

        [DllImport(Elm)] public static extern int elm_init(int argc, IntPtr argv);
        [DllImport(Elm)] public static extern void elm_run();
        [DllImport(Elm)] public static extern IntPtr elm_win_add(IntPtr parent, string name, int type);
        [DllImport(Elm)] public static extern void elm_win_title_set(IntPtr win, string title);
        [DllImport(Elm)] public static extern void elm_win_alpha_set(IntPtr win, [MarshalAs(UnmanagedType.U1)] bool alpha);
        [DllImport(Elm)] public static extern void elm_win_borderless_set(IntPtr win, [MarshalAs(UnmanagedType.U1)] bool borderless);
        [DllImport(Elm)] public static extern void elm_win_prop_focus_skip_set(IntPtr win, [MarshalAs(UnmanagedType.U1)] bool skip);
        [DllImport(Elm)] public static extern void elm_win_layer_set(IntPtr win, int layer);
        [DllImport(Elm)] public static extern int elm_win_aux_hint_add(IntPtr win, string hint, string val);
        [DllImport(Elm)] public static extern void elm_win_screen_size_get(IntPtr win, out int x, out int y, out int w, out int h);
        [DllImport(Elm)] public static extern void elm_win_activate(IntPtr win);
        // Evas_Modifier_Mask is an unsigned long long; the mode is an Elm_Win_Keygrab_Mode bit (TOPMOST = 1 << 9).
        [DllImport(Elm)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool elm_win_keygrab_set(IntPtr win, string key, ulong modifiers, ulong notModifiers, int priority, int grabMode);
        [DllImport(Elm)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool elm_win_keygrab_unset(IntPtr win, string key, ulong modifiers, ulong notModifiers);

        [DllImport(Evas)] public static extern IntPtr evas_object_evas_get(IntPtr obj);
        [DllImport(Evas)] public static extern void evas_object_move(IntPtr obj, int x, int y);
        [DllImport(Evas)] public static extern void evas_object_resize(IntPtr obj, int w, int h);
        [DllImport(Evas)] public static extern void evas_object_show(IntPtr obj);
        [DllImport(Evas)] public static extern void evas_object_hide(IntPtr obj);
        [DllImport(Evas)] public static extern void evas_object_color_set(IntPtr obj, int r, int g, int b, int a);
        [DllImport(Evas)] public static extern void evas_object_clip_set(IntPtr obj, IntPtr clip);
        [DllImport(Evas)] public static extern IntPtr evas_object_rectangle_add(IntPtr evas);
        [DllImport(Evas)] public static extern void evas_object_pass_events_set(IntPtr obj, [MarshalAs(UnmanagedType.U1)] bool pass);
        [DllImport(Evas)] public static extern void evas_object_event_callback_add(IntPtr obj, int type, EvasCb cb, IntPtr data);
        [DllImport(Evas)] public static extern void evas_object_focus_set(IntPtr obj, [MarshalAs(UnmanagedType.U1)] bool focus);
        [DllImport(Evas)] [return: MarshalAs(UnmanagedType.U1)] public static extern bool evas_object_key_grab(IntPtr obj, string keyname, ulong modifiers, ulong notModifiers, [MarshalAs(UnmanagedType.U1)] bool exclusive);
        [DllImport(Evas)] public static extern void evas_object_key_ungrab(IntPtr obj, string keyname, ulong modifiers, ulong notModifiers);

        [DllImport(Evas)] public static extern IntPtr evas_object_image_add(IntPtr evas);
        [DllImport(Evas)] public static extern void evas_object_image_file_set(IntPtr img, string file, string key);
        [DllImport(Evas)] public static extern int evas_object_image_load_error_get(IntPtr img);
        [DllImport(Evas)] public static extern void evas_object_image_load_size_set(IntPtr img, int w, int h);
        [DllImport(Evas)] public static extern void evas_object_image_filled_set(IntPtr img, [MarshalAs(UnmanagedType.U1)] bool filled);
        [DllImport(Evas)] public static extern void evas_object_image_smooth_scale_set(IntPtr img, [MarshalAs(UnmanagedType.U1)] bool smooth);
        [DllImport(Evas)] public static extern void evas_object_image_scale_hint_set(IntPtr img, int hint);
        [DllImport(Evas)] public static extern void evas_object_image_size_get(IntPtr img, out int w, out int h);
        [DllImport(Evas)] public static extern void evas_object_image_size_set(IntPtr img, int w, int h);
        [DllImport(Evas)] public static extern int evas_object_image_stride_get(IntPtr img);
        [DllImport(Evas)] public static extern IntPtr evas_object_image_data_get(IntPtr img, [MarshalAs(UnmanagedType.U1)] bool forWriting);
        [DllImport(Evas)] public static extern void evas_object_image_data_set(IntPtr img, IntPtr data);
        [DllImport(Evas)] public static extern void evas_object_image_data_update_add(IntPtr img, int x, int y, int w, int h);
        [DllImport(Evas)] public static extern void evas_object_image_alpha_set(IntPtr img, [MarshalAs(UnmanagedType.U1)] bool alpha);

        [DllImport(Evas)] public static extern IntPtr evas_object_text_add(IntPtr evas);
        [DllImport(Evas)] public static extern void evas_object_text_font_set(IntPtr txt, string font, int size);
        [DllImport(Evas)] public static extern void evas_object_text_text_set(IntPtr txt, string text);
        [DllImport(Evas)] public static extern int evas_object_text_horiz_advance_get(IntPtr txt);
        [DllImport(Evas)] public static extern int evas_object_text_vert_advance_get(IntPtr txt);
        [DllImport(Evas)] public static extern void evas_object_text_style_set(IntPtr txt, int style);
        [DllImport(Evas)] public static extern void evas_object_text_shadow_color_set(IntPtr txt, int r, int g, int b, int a);

        [DllImport(Ecore)] public static extern IntPtr ecore_timer_add(double inSeconds, TaskCb func, IntPtr data);

        [DllImport(EflUtil)] public static extern int efl_util_set_notification_window_level(IntPtr win, int level);

        // Development only (VETRO_DOORBELL_SNAPSHOT with ELM_DISPLAY=buffer on a desktop): never called on the TV.
        [DllImport("libecore_evas.so.1")] public static extern IntPtr ecore_evas_ecore_evas_get(IntPtr evas);
        [DllImport("libecore_evas.so.1")] public static extern IntPtr ecore_evas_buffer_pixels_get(IntPtr ee);
    }

    /// <summary>libc: setenv so that EFL's getenv sees the values (Environment.SetEnvironmentVariable does not reach it on Unix).</summary>
    internal static class Libc
    {
        private const string C = "libc.so.6";
        [DllImport(C, SetLastError = true)] public static extern int setenv(string name, string value, int overwrite);
        [DllImport(C)] public static extern uint getuid();
        [DllImport(C)] public static extern int getpid();
        [DllImport(C, SetLastError = true)] public static extern int kill(int pid, int sig);
        [DllImport(C)] public static extern int system(string command);
    }
}
