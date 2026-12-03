using System;
using System.Collections.Generic;
using System.Linq;

namespace OniLiveDev
{
    /// <summary>
    /// Places new symbol-frame pixels on a kanim page. Pure C#: a page is an
    /// RGBA32 buffer, row 0 at the top (the order of the UVs' v, which the parser flips,
    /// KGlobalAnimParser). In game the host converts a Texture2D to and from it.
    ///
    /// A symbol frame's W and H are twice its pixel size. Its UVs are pixel / page size, v from the top.
    /// Its centre X, Y is the pivot offset (0, 0 = centred).
    ///
    /// A new frame never moves art already on the page. It goes at the first free bottom-left position
    /// (candidate corners from the existing rects' edges, a 1 px gutter against bilinear bleed). When
    /// nothing fits, the page doubles (its smaller side first, power of two, up to MaxSide). Existing
    /// pixels keep their pixel position and only the UVs of every frame on the page are rescaled. So page
    /// growth invalidates nothing but normalised coordinates (page growth clears the paint undo history).
    /// </summary>
    public static class KanimAtlas
    {
        public const int MaxSide = 4096;
        public const int Gutter = 1;
        public const float UnitsPerPixel = 2f;

        public sealed class Page
        {
            public int W, H;
            public byte[] Rgba;     // W * H * 4, row 0 at the top

            public Page(int w, int h) { W = w; H = h; Rgba = new byte[w * h * 4]; }
        }

        public struct Rect
        {
            public int X, Y, W, H;
            public Rect(int x, int y, int w, int h) { X = x; Y = y; W = w; H = h; }
            public bool Overlaps(Rect o, int g) => X < o.X + o.W + g && o.X < X + W + g && Y < o.Y + o.H + g && o.Y < Y + H + g;
            public override string ToString() => $"({X},{Y} {W}x{H})";
        }

        /// <summary>A symbol frame's pixel rectangle on a page of the given size, from its UVs (rounded;
        /// some exporters pad by a fraction of a texel). Empty UVs give an empty rect.</summary>
        public static Rect PixelRect(KanimModel.SymbolFrame f, int pageW, int pageH)
        {
            int x0 = (int)Math.Round(f.U1 * pageW), y0 = (int)Math.Round(f.V1 * pageH);
            int x1 = (int)Math.Round(f.U2 * pageW), y1 = (int)Math.Round(f.V2 * pageH);
            return new Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
        }

        /// <summary>Every non-empty rect on page <paramref name="page"/>, except the frame being placed.</summary>
        public static List<Rect> Occupied(KanimModel.Build build, int page, int pageW, int pageH, KanimModel.SymbolFrame except = null)
        {
            var list = new List<Rect>();
            foreach (KanimModel.SymbolFrame f in build.Symbols.SelectMany(s => s.Frames))
            {
                if (f == except || f.ImageIdx != page) continue;
                Rect r = PixelRect(f, pageW, pageH);
                if (r.W > 0 && r.H > 0) list.Add(r);
            }
            return list;
        }

        /// <summary>The first free bottom-left position for a <paramref name="w"/> x <paramref name="h"/>
        /// rect on a page, top row first, then leftmost; false if none.</summary>
        public static bool FindSpot(List<Rect> used, int pageW, int pageH, int w, int h, out int x, out int y)
        {
            var xs = new SortedSet<int> { 0 };
            var ys = new SortedSet<int> { 0 };
            foreach (Rect r in used) { xs.Add(r.X + r.W + Gutter); ys.Add(r.Y + r.H + Gutter); }
            foreach (int cy in ys)
                foreach (int cx in xs)
                {
                    if (cx + w > pageW || cy + h > pageH) continue;
                    var c = new Rect(cx, cy, w, h);
                    if (!used.Any(r => r.Overlaps(c, Gutter))) { x = cx; y = cy; return true; }
                }
            x = y = -1;
            return false;
        }

        /// <summary>Places <paramref name="pxW"/> x <paramref name="pxH"/> pixels for symbol frame
        /// <paramref name="frame"/> on <paramref name="page"/> (its ImageIdx must be <paramref name="pageIdx"/>),
        /// growing the page when nothing fits. <paramref name="rgba"/> null = a blank (transparent) canvas.
        /// Sets the frame's UVs and its size W, H = 2 x pixels (X, Y, the pivot, are kept). On a grow,
        /// <paramref name="page"/> is replaced by the larger page and every frame on it gets new UVs.
        /// Null on success, else why (nothing changed).</summary>
        public static string Place(KanimModel.Build build, ref Page page, int pageIdx, KanimModel.SymbolFrame frame, int pxW, int pxH, byte[] rgba, out bool grew, out Rect at)
        {
            grew = false;
            at = default;
            if (frame.ImageIdx != pageIdx) return $"frame is on page {frame.ImageIdx}, not {pageIdx}";
            if (pxW < 1 || pxH < 1) return "a symbol frame needs at least 1x1 pixels";
            if (rgba != null && rgba.Length != pxW * pxH * 4) return $"pixel buffer is {rgba.Length} bytes, not {pxW}x{pxH}x4";
            if (pxW > MaxSide || pxH > MaxSide) return $"{pxW}x{pxH} is larger than a {MaxSide} page";
            List<Rect> used = Occupied(build, pageIdx, page.W, page.H, frame);
            int w = page.W, h = page.H;
            int x, y;
            while (!FindSpot(used, w, h, pxW, pxH, out x, out y))
            {
                if (w >= MaxSide && h >= MaxSide) return $"no room for {pxW}x{pxH} on a {MaxSide}x{MaxSide} page";
                if ((w <= h && w < MaxSide) || h >= MaxSide) w *= 2; else h *= 2;
            }
            if (w != page.W || h != page.H)
            {
                Page big = Grow(page, w, h);
                foreach (KanimModel.SymbolFrame f in build.Symbols.SelectMany(s => s.Frames))
                {
                    if (f == frame || f.ImageIdx != pageIdx) continue;
                    // Same pixels, bigger page: scale the normalised coordinates. Done in double and then
                    // rounded to float, so a frame that was on whole texels stays on whole texels.
                    f.U1 = (float)((double)f.U1 * page.W / w); f.U2 = (float)((double)f.U2 * page.W / w);
                    f.V1 = (float)((double)f.V1 * page.H / h); f.V2 = (float)((double)f.V2 * page.H / h);
                }
                page = big;
                grew = true;
            }
            Blit(page, x, y, pxW, pxH, rgba);
            frame.U1 = (float)x / page.W; frame.U2 = (float)(x + pxW) / page.W;
            frame.V1 = (float)y / page.H; frame.V2 = (float)(y + pxH) / page.H;
            frame.W = pxW * UnitsPerPixel;
            frame.H = pxH * UnitsPerPixel;
            at = new Rect(x, y, pxW, pxH);
            return null;
        }

        /// <summary>A larger page with the old one's pixels at the same pixel positions (top-left anchor).</summary>
        public static Page Grow(Page p, int w, int h)
        {
            var big = new Page(w, h);
            for (int row = 0; row < p.H; row++)
                Buffer.BlockCopy(p.Rgba, row * p.W * 4, big.Rgba, row * w * 4, p.W * 4);
            return big;
        }

        /// <summary>Writes a pxW x pxH block at (x, y); null clears it to transparent.</summary>
        public static void Blit(Page p, int x, int y, int pxW, int pxH, byte[] rgba)
        {
            for (int row = 0; row < pxH; row++)
            {
                int dst = ((y + row) * p.W + x) * 4;
                if (rgba == null) Array.Clear(p.Rgba, dst, pxW * 4);
                else Buffer.BlockCopy(rgba, row * pxW * 4, p.Rgba, dst, pxW * 4);
            }
        }

        /// <summary>The bounding box of the pixels whose alpha is above zero (an imported image's default
        /// trim); false if every pixel is transparent.</summary>
        public static bool Trim(byte[] rgba, int w, int h, out Rect r)
        {
            int x0 = w, y0 = h, x1 = -1, y1 = -1;
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    if (rgba[(y * w + x) * 4 + 3] != 0)
                    {
                        if (x < x0) x0 = x; if (x > x1) x1 = x;
                        if (y < y0) y0 = y; if (y > y1) y1 = y;
                    }
            r = x1 < 0 ? default : new Rect(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
            return x1 >= 0;
        }

        /// <summary>A sub-block of an RGBA32 buffer.</summary>
        public static byte[] Crop(byte[] rgba, int w, Rect r)
        {
            var o = new byte[r.W * r.H * 4];
            for (int row = 0; row < r.H; row++)
                Buffer.BlockCopy(rgba, ((r.Y + row) * w + r.X) * 4, o, row * r.W * 4, r.W * 4);
            return o;
        }

        /// <summary>The smallest power of two at or above n (a new kanim's first page side).</summary>
        public static int Pow2(int n)
        {
            int p = 1;
            while (p < n && p < MaxSide) p *= 2;
            return p;
        }
    }
}
