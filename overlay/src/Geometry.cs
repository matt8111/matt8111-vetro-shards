using System;
using System.Globalization;

namespace Doorbell
{
    internal struct Rect
    {
        public int X, Y, W, H;
        public Rect(int x, int y, int w, int h) { X = x; Y = y; W = w; H = h; }
        public override string ToString() { return W + "x" + H + "+" + X + "+" + Y; }
    }

    /// <summary>Where the window goes. All sizes in the compositor's pixels (1920x1080 on the TVs Vetro was measured on, even
    /// with a 4K panel); lengths in the options are given for a 1080-line screen and scaled to the real one.</summary>
    internal sealed class Layout
    {
        public Rect Window;      // on screen
        public Rect Video;       // inside the window
        public Rect Menu;        // inside the window, under the picture (empty without replies)
        public int Radius;       // outer corner radius
        public int Pad;          // frame around the picture
        public double Scale;     // screen height / 1080
        public double PxPerInch;

        /// <param name="tvInches">The panel's diagonal (55 for a QE55S99H).</param>
        /// <param name="pictureInches">The picture's diagonal, frame not counted.</param>
        /// <param name="aspect">Picture width / height (4:3 = 1.333).</param>
        /// <param name="corner">top-right, top-left, bottom-right or bottom-left.</param>
        /// <param name="margin">Gap to the screen edges, in 1080-line pixels.</param>
        /// <summary>The reply menu's height for <paramref name="rows"/> replies, in 1080-line pixels: a row each, a gap between,
        /// a hint line, padding. 0 without replies.</summary>
        public static int MenuHeight1080(int rows) { return rows <= 0 ? 0 : 10 + rows * 38 + (rows - 1) * 6 + 26 + 4; }

        public static Layout Compute(int screenW, int screenH, double tvInches, double pictureInches, double aspect,
            string corner, int margin, int nudgeX, int nudgeY, int menuRows = 0)
        {
            if (screenW < 320 || screenH < 240) { screenW = 1920; screenH = 1080; }
            if (!(tvInches >= 10 && tvInches <= 150)) tvInches = 55;
            if (!(aspect >= 0.5 && aspect <= 3)) aspect = 4.0 / 3.0;
            if (!(pictureInches >= 2 && pictureInches <= tvInches)) pictureInches = 8;
            var l = new Layout();
            l.Scale = screenH / 1080.0;
            l.PxPerInch = Math.Sqrt((double)screenW * screenW + (double)screenH * screenH) / tvInches;
            double diag = pictureInches * l.PxPerInch;
            double vw = diag * aspect / Math.Sqrt(aspect * aspect + 1), vh = vw / aspect;
            l.Pad = Math.Max(2, (int)Math.Round(4 * l.Scale));
            l.Radius = Math.Max(6, (int)Math.Round(14 * l.Scale));
            int m = (int)Math.Round(Math.Max(0, Math.Min(400, margin)) * l.Scale);
            int menuH = (int)Math.Round(MenuHeight1080(menuRows) * l.Scale);
            // Never wider or taller than 90% of the screen (the menu included).
            double fit = Math.Min(1.0, Math.Min((screenW * 0.9 - 2 * l.Pad) / vw, (screenH * 0.9 - 2 * l.Pad - menuH) / vh));
            int w = (int)Math.Round(vw * fit), h = (int)Math.Round(vh * fit);
            int ww = w + 2 * l.Pad, wh = h + 2 * l.Pad + menuH;
            string c = (corner ?? "top-right").ToLowerInvariant();
            bool right = !c.EndsWith("left"), bottom = c.StartsWith("bottom");
            int x = right ? screenW - m - ww : m, y = bottom ? screenH - m - wh : m;
            x = Clamp(x + nudgeX, 0, Math.Max(0, screenW - ww));
            y = Clamp(y + nudgeY, 0, Math.Max(0, screenH - wh));
            l.Window = new Rect(x, y, ww, wh);
            l.Video = new Rect(l.Pad, l.Pad, w, h);
            l.Menu = new Rect(l.Pad, l.Pad + h, w, menuH);
            return l;
        }

        /// <summary>The picture of size iw x ih inside the box: "cover" fills it (and is clipped), "contain" shows all of it.</summary>
        public static Rect Fit(int iw, int ih, Rect box, bool cover)
        {
            if (iw <= 0 || ih <= 0) return box;
            double s = cover ? Math.Max((double)box.W / iw, (double)box.H / ih) : Math.Min((double)box.W / iw, (double)box.H / ih);
            int w = (int)Math.Round(iw * s), h = (int)Math.Round(ih * s);
            return new Rect(box.X + (box.W - w) / 2, box.Y + (box.H - h) / 2, w, h);
        }

        public static double ParseAspect(string s)
        {
            if (string.IsNullOrEmpty(s)) return 4.0 / 3.0;
            string[] p = s.Split(':', '/', 'x');
            double a, b;
            if (p.Length == 2 && double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out a) &&
                double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out b) && a > 0 && b > 0) return a / b;
            if (p.Length == 1 && double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out a) && a > 0) return a;
            return 4.0 / 3.0;
        }

        private static int Clamp(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }
    }

    /// <summary>Pixels for the generated images (no picture files ship with a Shard): premultiplied ARGB, one uint per pixel,
    /// as EFL keeps them. Edges are antialiased from the signed distance to a rounded rectangle.</summary>
    internal static class Paint
    {
        /// <summary>Signed distance from (px,py) to a rounded rectangle: negative inside.</summary>
        public static double RoundRectDistance(double px, double py, double x, double y, double w, double h, double r)
        {
            r = Math.Max(0, Math.Min(r, Math.Min(w, h) / 2));
            double cx = x + w / 2, cy = y + h / 2;
            double qx = Math.Abs(px - cx) - (w / 2 - r), qy = Math.Abs(py - cy) - (h / 2 - r);
            double ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
            return Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - r;
        }

        private static double Cover(double d) { return d <= -0.5 ? 1 : d >= 0.5 ? 0 : 0.5 - d; }

        public static uint Premul(int rgb, double alpha)
        {
            int a = (int)Math.Round(Math.Max(0, Math.Min(1, alpha)) * 255);
            uint r = (uint)(((rgb >> 16) & 255) * a / 255), g = (uint)(((rgb >> 8) & 255) * a / 255), b = (uint)((rgb & 255) * a / 255);
            return ((uint)a << 24) | (r << 16) | (g << 8) | b;
        }

        /// <summary>A filled rounded rectangle the size of the image.</summary>
        public static uint[] Filled(int w, int h, int radius, int rgb, double alpha)
        {
            var px = new uint[w * h];
            for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                {
                    double c = Cover(RoundRectDistance(i + 0.5, j + 0.5, 0, 0, w, h, radius));
                    if (c > 0) px[j * w + i] = Premul(rgb, alpha * c);
                }
            return px;
        }

        /// <summary>The frame drawn over the picture: the body colour between the outer edge and a rounded hole, so the picture
        /// gets rounded corners, and a thin light line along the outer edge.</summary>
        public static uint[] Frame(int w, int h, int radius, Rect hole, int holeRadius, int bodyRgb, double bodyAlpha,
            double borderWidth, int borderRgb, double borderAlpha)
        {
            var px = new uint[w * h];
            for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                {
                    double x = i + 0.5, y = j + 0.5;
                    double dOut = RoundRectDistance(x, y, 0, 0, w, h, radius);
                    double outer = Cover(dOut);
                    if (outer <= 0) continue;
                    double inHole = Cover(RoundRectDistance(x, y, hole.X, hole.Y, hole.W, hole.H, holeRadius));
                    double baseA = bodyAlpha * outer * (1 - inHole);
                    double ring = outer * Math.Max(0, Math.Min(1, borderWidth + 0.5 + dOut));   // -dOut is the depth inside
                    double ba = borderAlpha * ring;
                    double a = ba + baseA * (1 - ba);
                    if (a <= 0) continue;
                    double r = (((borderRgb >> 16) & 255) * ba + ((bodyRgb >> 16) & 255) * baseA * (1 - ba));
                    double g = (((borderRgb >> 8) & 255) * ba + ((bodyRgb >> 8) & 255) * baseA * (1 - ba));
                    double b = ((borderRgb & 255) * ba + (bodyRgb & 255) * baseA * (1 - ba));
                    px[j * w + i] = ((uint)Math.Round(a * 255) << 24) | ((uint)Math.Round(r) << 16) | ((uint)Math.Round(g) << 8) | (uint)Math.Round(b);
                }
            return px;
        }

        /// <summary>Black that fades in from the top (transparent) to the bottom (alpha), behind the caption.</summary>
        public static uint[] Shade(int w, int h, double alpha)
        {
            var px = new uint[w * h];
            for (int j = 0; j < h; j++)
            {
                double t = (j + 0.5) / h;
                uint v = Premul(0, alpha * t * t);
                for (int i = 0; i < w; i++) px[j * w + i] = v;
            }
            return px;
        }

        public static string Clock(double seconds)
        {
            int s = (int)Math.Ceiling(Math.Max(0, seconds));
            return (s / 60) + ":" + (s % 60).ToString("00", CultureInfo.InvariantCulture);
        }
    }
}
