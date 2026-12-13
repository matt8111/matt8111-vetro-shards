using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Doorbell
{
    /// <summary>
    /// The ding-dong played when the popup appears (and again when a new ring extends it): two bell notes, E5 then C5,
    /// made here from a few decaying partials, so no sound file ships with the Shard.
    /// It is played through Tizen's raw audio output (libcapi-media-audio-io, the TV's own sound path); when that library
    /// or its call is refused, through the first of paplay, aplay or gst-launch-1.0 that works with a WAV file.
    /// None of this was tried on a TV yet: the popup's log says which way worked.
    /// </summary>
    internal static class Chime
    {
        public const int Rate = 44100;

        // (frequency ratio, amplitude, decay time constant in seconds) of a bell-like tone.
        private static readonly double[][] Partials =
        {
            new[] { 1.0, 1.00, 0.90 },
            new[] { 2.0, 0.45, 0.55 },
            new[] { 3.0, 0.22, 0.35 },
            new[] { 4.16, 0.12, 0.22 },
            new[] { 5.43, 0.07, 0.15 },
        };

        /// <summary>16-bit mono samples. <paramref name="volume"/> 1-100; the peak is at most about -1 dBFS at 100.</summary>
        public static short[] Synthesize(int volume)
        {
            double gain = Math.Pow(Math.Max(0, Math.Min(100, volume)) / 100.0, 2) * 0.89;
            int n = (int)(Rate * 2.6);
            var mix = new double[n];
            AddNote(mix, 659.26, 0.00);   // ding (E5)
            AddNote(mix, 523.25, 0.55);   // dong (C5)
            double peak = 0;
            for (int i = 0; i < n; i++) peak = Math.Max(peak, Math.Abs(mix[i]));
            var pcm = new short[n];
            for (int i = 0; i < n; i++)
            {
                // A short fade at the very end so the sound never stops on a click.
                double tail = i > n - 2000 ? (n - i) / 2000.0 : 1;
                pcm[i] = (short)Math.Round(mix[i] / peak * gain * tail * 32767);
            }
            return pcm;
        }

        private static void AddNote(double[] mix, double f0, double start)
        {
            int s0 = (int)(start * Rate);
            for (int i = s0; i < mix.Length; i++)
            {
                double t = (i - s0) / (double)Rate;
                double attack = t < 0.004 ? t / 0.004 : 1;   // 4 ms: a strike, without a click
                double v = 0;
                foreach (double[] p in Partials) v += p[1] * Math.Exp(-t / p[2]) * Math.Sin(2 * Math.PI * f0 * p[0] * t);
                mix[i] += attack * v;
            }
        }

        public static byte[] Wav(short[] pcm)
        {
            int data = pcm.Length * 2;
            var ms = new MemoryStream(44 + data);
            var w = new BinaryWriter(ms);
            w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' }); w.Write(36 + data);
            w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
            w.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' }); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' }); w.Write(data);
            foreach (short s in pcm) w.Write(s);
            w.Flush();
            return ms.ToArray();
        }

        private static int _playing;

        /// <summary>Plays it on a background thread (the window's loop never waits for the sound). A chime still playing is not
        /// started twice.</summary>
        public static void PlayAsync(int volume, string runDir, Action<string> log)
        {
            if (volume <= 0) return;
            if (Interlocked.Exchange(ref _playing, 1) == 1) return;
            var t = new Thread(() =>
            {
                try { Play(volume, runDir, log); }
                catch (Exception ex) { log("ding-dong: " + ex.Message); }
                finally { Interlocked.Exchange(ref _playing, 0); }
            }) { IsBackground = true, Name = "doorbell-chime" };
            t.Start();
        }

        private static string _way;   // the way that worked, tried first next time

        public static void Play(int volume, string runDir, Action<string> log)
        {
            short[] pcm = Synthesize(volume);
            if (_way == null || _way == "audio-io")
            {
                string why = AudioIo(pcm);
                if (why == null) { if (_way == null) log("ding-dong played (audio-io)"); _way = "audio-io"; return; }
                if (_way == null) log("ding-dong: audio-io " + why + "; trying the command-line players");
            }
            string wav = Path.Combine(runDir, "chime.wav"), rc = Path.Combine(runDir, "chime.rc");
            File.WriteAllBytes(wav, Wav(pcm));
            try { File.Delete(rc); } catch (Exception) { }
            // EFL reaps the window's child processes itself (ecore's SIGCHLD handler), so .NET never learns when one ends: the
            // script writes which player worked into a file instead, and nothing here waits on the process.
            var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(PlayerScript(wav, rc, _way != null && _way != "audio-io" ? _way : null));
            using (Process.Start(psi)) { }
            string got = null;
            for (int i = 0; i < 100 && got == null; i++)
            {
                Thread.Sleep(100);
                try { if (File.Exists(rc)) got = File.ReadAllText(rc).Trim(); } catch (Exception) { }
            }
            if (got != null && got != "none" && got.Length > 0)
            {
                if (_way != got) log("ding-dong played (" + got + ")");
                _way = got;
                return;
            }
            log(got == null ? "ding-dong: the players did not answer within 10 s" : "ding-dong: no way to play sound worked (audio-io, paplay, aplay, gst-launch-1.0)");
            _way = null;
        }

        /// <summary>Tries the command-line players in order (only <paramref name="only"/> when one worked before), as root with
        /// Tizen's PulseAudio socket when there is one, and writes the name of the one that played, or "none", to <paramref name="rc"/>.</summary>
        public static string PlayerScript(string wav, string rc, string only)
        {
            string f = "'" + wav.Replace("'", "'\\''") + "'", r = "'" + rc.Replace("'", "'\\''") + "'";
            var sb = new System.Text.StringBuilder();
            sb.Append("[ -S /run/pulse/native ] && [ -z \"$PULSE_SERVER\" ] && export PULSE_SERVER=unix:/run/pulse/native\n");
            sb.Append("play() { command -v \"$1\" >/dev/null 2>&1 || return 1; \"$@\" </dev/null >/dev/null 2>&1; }\n");
            foreach (string[] p in Players)
            {
                if (only != null && p[0] != only) continue;
                sb.Append("if play ").Append(p[1].Replace("{f}", f)).Append("; then echo ").Append(p[0]).Append(" > ").Append(r).Append("; exit 0; fi\n");
            }
            sb.Append("echo none > ").Append(r).Append("\n");
            return sb.ToString();
        }

        /// <summary>Command-line players: name, command ({f} is the WAV file).</summary>
        public static readonly string[][] Players =
        {
            new[] { "paplay", "paplay {f}" },
            new[] { "aplay", "aplay -q {f}" },
            new[] { "gst-launch-1.0", "gst-launch-1.0 -q filesrc location={f} ! wavparse ! audioconvert ! audioresample ! autoaudiosink" },
        };

        // ---- libcapi-media-audio-io (Tizen): AUDIO_CHANNEL_MONO = 0x80, AUDIO_SAMPLE_TYPE_S16_LE = 0x71 ----
        private const string AudioIoLib = "libcapi-media-audio-io.so.0";
        [DllImport(AudioIoLib)] private static extern int audio_out_create_new(int sampleRate, int channel, int type, out IntPtr output);
        [DllImport(AudioIoLib)] private static extern int audio_out_prepare(IntPtr output);
        [DllImport(AudioIoLib)] private static extern int audio_out_write(IntPtr output, byte[] buffer, uint length);
        [DllImport(AudioIoLib)] private static extern int audio_out_drain(IntPtr output);
        [DllImport(AudioIoLib)] private static extern int audio_out_unprepare(IntPtr output);
        [DllImport(AudioIoLib)] private static extern int audio_out_destroy(IntPtr output);

        /// <summary>Null when played, otherwise why not.</summary>
        private static string AudioIo(short[] pcm)
        {
            IntPtr h = IntPtr.Zero;
            try
            {
                int r = audio_out_create_new(Rate, 0x80, 0x71, out h);
                if (r != 0 || h == IntPtr.Zero) return "create failed (" + r + ")";
                r = audio_out_prepare(h);
                if (r != 0) return "prepare failed (" + r + ")";
                var bytes = new byte[pcm.Length * 2];
                Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
                const int chunk = 8192;
                var buf = new byte[chunk];
                for (int off = 0; off < bytes.Length;)
                {
                    int len = Math.Min(chunk, bytes.Length - off);
                    Buffer.BlockCopy(bytes, off, buf, 0, len);
                    int w = audio_out_write(h, buf, (uint)len);
                    if (w <= 0) return "write failed (" + w + ")";
                    off += w;
                }
                try { audio_out_drain(h); } catch (EntryPointNotFoundException) { Thread.Sleep(pcm.Length * 1000 / Rate); }
                audio_out_unprepare(h);
                return null;
            }
            catch (DllNotFoundException) { return "library missing"; }
            catch (EntryPointNotFoundException ex) { return "call missing: " + ex.Message; }
            finally
            {
                if (h != IntPtr.Zero) { try { audio_out_destroy(h); } catch (Exception) { } }
            }
        }
    }
}
