using System;
using System.Collections.Generic;
using System.IO;

namespace OniLiveDev
{
    /// <summary>
    /// File > Export animation to GIF: one bank of a studio kanim drawn frame by frame on the CPU
    /// from the saved triplet (build symbol frames on the atlas page, each element's 2x3 transform and tint), and
    /// written as a looping GIF89a with a transparent background.
    ///
    /// Space: anim units, y down (KanimCreate.FrameBounds); KanimAtlas.UnitsPerPixel units per output pixel at scale 1.
    /// Draw order: element 0 is the top layer (Layer > Merge Down merges index into index + 1), so elements draw from
    /// the last to the first. Sampling is nearest texel, the game's point-filtered look.
    /// Colour: 255 colours by median cut over a 5-bit-per-channel histogram of every frame; index 0 is transparent
    /// (alpha below 128). Frame delays follow the bank's Rate, rounded to centiseconds with the error carried, never
    /// below 2 cs (browsers slow anything shorter to 10 cs).
    /// </summary>
    public static class KanimGif
    {
        public const int MaxSide = 2048;
        public const int MaxFrames = 2000;

        /// <summary>Draws every frame of <paramref name="bank"/> and encodes the GIF. Null on success, else why.</summary>
        public static string Make(KanimModel.Build build, KanimAtlas.Page page, KanimModel.Bank bank, int scale, out byte[] gif, out int w, out int h)
        {
            gif = null; w = h = 0;
            if (bank.Frames.Count == 0) return "bank " + bank.Name + " has no frames";
            if (bank.Frames.Count > MaxFrames) return $"bank {bank.Name} has {bank.Frames.Count} frames (the GIF export stops at {MaxFrames})";
            scale = Math.Max(1, Math.Min(8, scale));
            float upp = KanimAtlas.UnitsPerPixel / scale;

            // One canvas for the whole bank: the union of every element's transformed symbol rectangle.
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            foreach (KanimModel.Frame f in bank.Frames)
                foreach (KanimModel.Element e in f.Elements)
                {
                    KanimModel.SymbolFrame sf = KanimCreate.SymbolFrameOf(build, e.Symbol, e.Frame);
                    if (sf == null) continue;
                    Corners(sf, e, out float ax, out float ay, out float bx, out float by);
                    x0 = Math.Min(x0, ax); y0 = Math.Min(y0, ay); x1 = Math.Max(x1, bx); y1 = Math.Max(y1, by);
                }
            if (x0 > x1) return "bank " + bank.Name + ": no element finds its symbol frame (nothing to draw)";
            w = Math.Max(1, (int)Math.Ceiling((x1 - x0) / upp));
            h = Math.Max(1, (int)Math.Ceiling((y1 - y0) / upp));
            if (w > MaxSide || h > MaxSide) return $"the animation is {w} x {h} px at scale {scale} (the GIF export stops at {MaxSide})";

            var frames = new List<float[]>(bank.Frames.Count);
            foreach (KanimModel.Frame f in bank.Frames)
                frames.Add(Draw(build, page, f, x0, y0, upp, w, h));

            byte[] pal = Palette(frames, out byte[] binToIndex);
            var delays = new int[frames.Count];
            float rate = bank.Rate > 0f ? bank.Rate : 30f;
            double carry = 0;
            for (int i = 0; i < delays.Length; i++)
            {
                double want = 100.0 / rate + carry;
                int cs = Math.Max(2, (int)Math.Round(want));
                carry = want - cs;
                delays[i] = cs;
            }

            using (var ms = new MemoryStream())
            {
                Header(ms, w, h, pal);
                var idx = new byte[w * h];
                for (int i = 0; i < frames.Count; i++)
                {
                    float[] px = frames[i];
                    for (int p = 0; p < idx.Length; p++)
                    {
                        int k = p * 4;
                        idx[p] = px[k + 3] < 0.5f ? (byte)0 : binToIndex[Bin(px[k], px[k + 1], px[k + 2])];
                    }
                    Image(ms, w, h, delays[i], idx);
                }
                ms.WriteByte(0x3B);
                gif = ms.ToArray();
            }
            return null;
        }

        // ------------------------------------------------------------ drawing

        private static void Corners(KanimModel.SymbolFrame sf, KanimModel.Element e, out float ax, out float ay, out float bx, out float by)
        {
            ax = ay = float.MaxValue; bx = by = float.MinValue;
            for (int c = 0; c < 4; c++)
            {
                float px = sf.X + ((c & 1) == 0 ? -0.5f : 0.5f) * sf.W;
                float py = sf.Y + ((c & 2) == 0 ? -0.5f : 0.5f) * sf.H;
                float tx = e.M00 * px + e.M01 * py + e.M02;
                float ty = e.M10 * px + e.M11 * py + e.M12;
                ax = Math.Min(ax, tx); bx = Math.Max(bx, tx);
                ay = Math.Min(ay, ty); by = Math.Max(by, ty);
            }
        }

        /// <summary>One frame as straight-alpha RGBA floats (0..1), row 0 at the top.</summary>
        private static float[] Draw(KanimModel.Build build, KanimAtlas.Page page, KanimModel.Frame f, float ox, float oy, float upp, int w, int h)
        {
            var o = new float[w * h * 4];
            for (int n = f.Elements.Count - 1; n >= 0; n--)
            {
                KanimModel.Element e = f.Elements[n];
                KanimModel.SymbolFrame sf = KanimCreate.SymbolFrameOf(build, e.Symbol, e.Frame);
                if (sf == null || sf.W <= 0f || sf.H <= 0f) continue;
                KanimAtlas.Rect pr = KanimAtlas.PixelRect(sf, page.W, page.H);
                if (pr.W <= 0 || pr.H <= 0) continue;
                float det = e.M00 * e.M11 - e.M01 * e.M10;
                if (Math.Abs(det) < 1e-8f) continue;
                float alpha = Clamp01(e.A), tint = Clamp01(e.R);
                if (alpha <= 0f) continue;

                Corners(sf, e, out float ax, out float ay, out float bx, out float by);
                int px0 = Math.Max(0, (int)Math.Floor((ax - ox) / upp)), px1 = Math.Min(w - 1, (int)Math.Ceiling((bx - ox) / upp));
                int py0 = Math.Max(0, (int)Math.Floor((ay - oy) / upp)), py1 = Math.Min(h - 1, (int)Math.Ceiling((by - oy) / upp));
                float left = sf.X - 0.5f * sf.W, top = sf.Y - 0.5f * sf.H;
                for (int py = py0; py <= py1; py++)
                {
                    float fy = oy + (py + 0.5f) * upp - e.M12;
                    for (int px = px0; px <= px1; px++)
                    {
                        float fx = ox + (px + 0.5f) * upp - e.M02;
                        float lx = (e.M11 * fx - e.M01 * fy) / det;
                        float ly = (-e.M10 * fx + e.M00 * fy) / det;
                        float u = (lx - left) / sf.W, v = (ly - top) / sf.H;
                        if (u < 0f || u >= 1f || v < 0f || v >= 1f) continue;
                        int tx = pr.X + Math.Min(pr.W - 1, (int)(u * pr.W));
                        int ty = pr.Y + Math.Min(pr.H - 1, (int)(v * pr.H));
                        if (tx < 0 || ty < 0 || tx >= page.W || ty >= page.H) continue;
                        int t = (ty * page.W + tx) * 4;
                        float sa = page.Rgba[t + 3] / 255f * alpha;
                        if (sa <= 0f) continue;
                        int k = (py * w + px) * 4;
                        float da = o[k + 3], oa = sa + da * (1f - sa);
                        for (int c = 0; c < 3; c++)
                        {
                            float s = page.Rgba[t + c] / 255f * tint;
                            o[k + c] = (s * sa + o[k + c] * da * (1f - sa)) / oa;
                        }
                        o[k + 3] = oa;
                    }
                }
            }
            return o;
        }

        private static float Clamp01(float x) => x < 0f ? 0f : x > 1f ? 1f : x;

        // ------------------------------------------------------------ palette

        private static int Bin(float r, float g, float b) =>
            (Q(r) << 10) | (Q(g) << 5) | Q(b);

        private static int Q(float c) => Math.Min(31, Math.Max(0, (int)(c * 31f + 0.5f)));

        /// <summary>A 256-entry RGB palette (index 0 = transparent) and the index of every used 15-bit bin.</summary>
        private static byte[] Palette(List<float[]> frames, out byte[] binToIndex)
        {
            var count = new int[1 << 15];
            foreach (float[] px in frames)
                for (int k = 0; k < px.Length; k += 4)
                    if (px[k + 3] >= 0.5f) count[Bin(px[k], px[k + 1], px[k + 2])]++;
            var used = new List<int>();
            for (int b = 0; b < count.Length; b++) if (count[b] > 0) used.Add(b);

            // Median cut: split the box with the widest channel range at its weighted median until 255 boxes.
            var boxes = new List<List<int>>();
            if (used.Count > 0) boxes.Add(used);
            while (boxes.Count < 255)
            {
                int best = -1, bestRange = 0, bestCh = 0;
                for (int i = 0; i < boxes.Count; i++)
                {
                    if (boxes[i].Count < 2) continue;
                    for (int ch = 0; ch < 3; ch++)
                    {
                        int lo = 31, hi = 0;
                        foreach (int b in boxes[i]) { int v = (b >> (10 - 5 * ch)) & 31; if (v < lo) lo = v; if (v > hi) hi = v; }
                        if (hi - lo > bestRange) { bestRange = hi - lo; best = i; bestCh = ch; }
                    }
                }
                if (best < 0) break;
                List<int> box = boxes[best];
                int shift = 10 - 5 * bestCh;
                box.Sort((p, q) => ((p >> shift) & 31).CompareTo((q >> shift) & 31));
                long total = 0; foreach (int b in box) total += count[b];
                long run = 0; int cut = 1;
                for (int i = 0; i < box.Count - 1; i++)
                {
                    run += count[box[i]];
                    cut = i + 1;
                    if (run * 2 >= total) break;
                }
                boxes[best] = box.GetRange(0, cut);
                boxes.Add(box.GetRange(cut, box.Count - cut));
            }

            var pal = new byte[256 * 3];
            binToIndex = new byte[1 << 15];
            for (int i = 0; i < boxes.Count; i++)
            {
                long r = 0, g = 0, bl = 0, n = 0;
                foreach (int b in boxes[i])
                {
                    long c = count[b];
                    r += ((b >> 10) & 31) * c; g += ((b >> 5) & 31) * c; bl += (b & 31) * c; n += c;
                    binToIndex[b] = (byte)(i + 1);
                }
                pal[(i + 1) * 3] = (byte)(r * 255 / (31 * n));
                pal[(i + 1) * 3 + 1] = (byte)(g * 255 / (31 * n));
                pal[(i + 1) * 3 + 2] = (byte)(bl * 255 / (31 * n));
            }
            return pal;
        }

        // ------------------------------------------------------------ GIF89a

        private static void U16(Stream s, int v) { s.WriteByte((byte)(v & 0xFF)); s.WriteByte((byte)((v >> 8) & 0xFF)); }

        private static void Header(Stream s, int w, int h, byte[] pal)
        {
            foreach (char c in "GIF89a") s.WriteByte((byte)c);
            U16(s, w); U16(s, h);
            s.WriteByte(0xF7);              // global colour table, 8-bit colour resolution, 256 entries
            s.WriteByte(0);                 // background index (transparent)
            s.WriteByte(0);                 // no aspect ratio
            s.Write(pal, 0, pal.Length);
            // NETSCAPE2.0: loop forever.
            s.WriteByte(0x21); s.WriteByte(0xFF); s.WriteByte(11);
            foreach (char c in "NETSCAPE2.0") s.WriteByte((byte)c);
            s.WriteByte(3); s.WriteByte(1); U16(s, 0); s.WriteByte(0);
        }

        private static void Image(Stream s, int w, int h, int delay, byte[] idx)
        {
            // Graphic control: dispose to background (each frame starts clear), transparent index 0.
            s.WriteByte(0x21); s.WriteByte(0xF9); s.WriteByte(4);
            s.WriteByte((2 << 2) | 1);
            U16(s, delay);
            s.WriteByte(0);
            s.WriteByte(0);
            s.WriteByte(0x2C); U16(s, 0); U16(s, 0); U16(s, w); U16(s, h); s.WriteByte(0);
            const int minCode = 8;
            s.WriteByte(minCode);
            byte[] data = Lzw(idx, minCode);
            for (int i = 0; i < data.Length; i += 255)
            {
                int n = Math.Min(255, data.Length - i);
                s.WriteByte((byte)n);
                s.Write(data, i, n);
            }
            s.WriteByte(0);
        }

        /// <summary>GIF LZW (variable code width up to 12 bits, clear code when the table fills).</summary>
        private static byte[] Lzw(byte[] idx, int minCode)
        {
            int clear = 1 << minCode, end = clear + 1;
            var outp = new List<byte>(idx.Length / 2 + 16);
            int bits = 0, acc = 0;
            int width = minCode + 1, next = end + 1;
            var table = new Dictionary<int, int>(4096);

            void Emit(int code)
            {
                acc |= code << bits;
                bits += width;
                while (bits >= 8) { outp.Add((byte)(acc & 0xFF)); acc >>= 8; bits -= 8; }
            }

            Emit(clear);
            if (idx.Length == 0) { Emit(end); if (bits > 0) outp.Add((byte)(acc & 0xFF)); return outp.ToArray(); }
            int prefix = idx[0];
            for (int i = 1; i < idx.Length; i++)
            {
                int k = idx[i];
                int key = (prefix << 8) | k;
                if (table.TryGetValue(key, out int code)) { prefix = code; continue; }
                Emit(prefix);
                if (next < 4095)  // giflib stops at LZ_MAX_CODE 4095 and clears
                {
                    table[key] = next++;
                    if (next > (1 << width) && width < 12) width++;
                }
                else
                {
                    Emit(clear);
                    table.Clear();
                    width = minCode + 1;
                    next = end + 1;
                }
                prefix = k;
            }
            Emit(prefix);
            Emit(end);
            if (bits > 0) outp.Add((byte)(acc & 0xFF));
            return outp.ToArray();
        }
    }
}
