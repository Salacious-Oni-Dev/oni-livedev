using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace OniLiveDev
{
    /// <summary>
    /// Kanim Studio: the property-track model. Pure C#, no UI; the studio's authoring layer over a fully baked kanim.
    ///
    /// A kanim frame is a flat list of elements, each a symbol frame + 2x3 affine + colour + order + flags
    /// (KanimModel.Element). Here a bank is a set of PARTS, each with one track per property; BAKE evaluates every
    /// track at every frame and writes plain KanimModel frames. Part identity is the one KanimInterp.Match uses
    /// (symbol hash, folder hash, n-th occurrence of that pair in the frame's draw order).
    ///
    /// Properties. The 2x2 part of the affine is split as KanimInterp.Decompose does, M = R(rot) * [[sx, k], [0, sy]],
    /// so a part has PosX, PosY (M02, M12), Rot (radians, unwrapped so neighbouring frames never jump by 2 pi),
    /// ScaleX, ScaleY and Skew (k). The brief says "skew folded into the two scales"; it cannot be folded without
    /// changing the picture, so Skew is its own track (import reports how much real skew a kanim carries). Colour:
    /// Opacity (A) and TintR/G/B (R, G, B; the game uses A * R, KGlobalAnimParser, but all four are kept so
    /// a bake is byte-equal). Step-only: ImageFrame (symbol frame), ZOrder (index in the frame's draw list), Visible
    /// (the part is in that frame), Flags, Order (the float the parser reads and discards) and Zeros (which of the
    /// four 2x2 entries are exactly 0, bits 0-3, and which of those are -0, bits 4-7: cos 90 degrees in double is not
    /// 0, and no rotation/scale value carries the sign of a zero; a bake writes those entries as that zero), and Fix00..Fix11
    /// (source entry minus its recomposition in double, nonzero only where cancellation makes the double recomposition
    /// miss the float: a waterpurifier element has M01 = -6.1e-13 from two 0.04 terms; at most ~1e-16 in size, so an edit
    /// of Rot or the scales stays correct with them in place).
    ///
    /// A key is (frame, value, interpolation of the segment that starts at it). Hold keeps the value to the next
    /// key; Linear lerps; Bezier uses the key's out handle and the next key's in handle (offsets in frames and value
    /// units); EaseIn/EaseOut/EaseInOut are Bezier presets (CSS cubic-bezier 0.42,0,1,1 / 0,0,0.58,1 / 0.42,0,0.58,1).
    /// Before the first key a track holds the first value. A part with no key on a property keeps its Base value.
    ///
    /// Groups are authoring-only parents: a group has its own PosX/PosY/Rot/ScaleX/ScaleY tracks about a pivot and
    /// an optional parent group; a member's baked affine is group affine x the part's own (baked flat, as a kanim
    /// has no hierarchy). Import makes no groups.
    ///
    /// IMPORT with no simplify keys every property at every frame the part is in, so BAKE reproduces the source
    /// frames; tests/kanim-tracks proves the anim.bytes re-pack byte-equal. SIMPLIFY then drops keys a linear
    /// segment reproduces within a tolerance (default 0.25 px, 0.25 degrees, 0.5 % of scale/colour).
    /// </summary>
    public static class KanimTracks
    {
        /// <summary>Text format: 1 stores property tracks; 2 adds the bank's "pulse" line (KanimPulse). Write emits 1 when a bank has
        /// no pulse, so text without a pulse stays byte-for-byte what it was.</summary>
        public const int FormatVersion = 2;

        public enum Prop { PosX, PosY, Rot, ScaleX, ScaleY, Skew, Opacity, TintR, TintG, TintB, ImageFrame, ZOrder, Visible, Flags, Order, Zeros, Fix00, Fix10, Fix01, Fix11 }

        public enum Interp { Hold, Linear, Bezier, EaseIn, EaseOut, EaseInOut }

        public static readonly Prop[] Transform = { Prop.PosX, Prop.PosY, Prop.Rot, Prop.ScaleX, Prop.ScaleY };
        public static readonly Prop[] All = (Prop[])Enum.GetValues(typeof(Prop));

        public static bool IsStep(Prop p) => p >= Prop.ImageFrame;

        public struct Key
        {
            public int Frame;
            public double Value;
            public Interp Interp;
            /// <summary>Bezier handles relative to the key: out = towards the next key, in = from the previous one.</summary>
            public double OutDx, OutDy, InDx, InDy;
        }

        public sealed class Track
        {
            public List<Key> Keys = new List<Key>();

            public void Set(int frame, double value, Interp interp = Interp.Linear)
            {
                int i = Find(frame);
                var k = new Key { Frame = frame, Value = value, Interp = interp };
                if (i >= 0) Keys[i] = k;
                else Keys.Insert(~i, k);
            }

            /// <summary>Index of the key at <paramref name="frame"/>, else ~(where it would go).</summary>
            public int Find(int frame)
            {
                int lo = 0, hi = Keys.Count - 1;
                while (lo <= hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (Keys[mid].Frame == frame) return mid;
                    if (Keys[mid].Frame < frame) lo = mid + 1; else hi = mid - 1;
                }
                return ~lo;
            }

            public double Eval(double frame)
            {
                if (Keys.Count == 0) return double.NaN;
                if (frame <= Keys[0].Frame) return Keys[0].Value;
                Key last = Keys[Keys.Count - 1];
                if (frame >= last.Frame) return last.Value;
                int i = Find((int)Math.Floor(frame));
                if (i < 0) i = ~i - 1;
                Key a = Keys[i];
                if (frame == a.Frame) return a.Value;
                Key b = Keys[i + 1];
                double span = b.Frame - a.Frame, t = (frame - a.Frame) / span;
                switch (a.Interp)
                {
                    case Interp.Hold: return a.Value;
                    case Interp.Linear: return a.Value + (b.Value - a.Value) * t;
                    case Interp.Bezier:
                        return Cubic(a.Frame, a.Value, a.Frame + a.OutDx, a.Value + a.OutDy, b.Frame + b.InDx, b.Value + b.InDy, b.Frame, b.Value, frame);
                    default:
                        Preset(a.Interp, out double x1, out double y1, out double x2, out double y2);
                        double dv = b.Value - a.Value;
                        return Cubic(a.Frame, a.Value, a.Frame + x1 * span, a.Value + y1 * dv, a.Frame + x2 * span, a.Value + y2 * dv, b.Frame, b.Value, frame);
                }
            }

            public Track Clone() => new Track { Keys = new List<Key>(Keys) };
        }

        public static void Preset(Interp i, out double x1, out double y1, out double x2, out double y2)
        {
            switch (i)
            {
                case Interp.EaseIn: x1 = 0.42; y1 = 0; x2 = 1; y2 = 1; break;
                case Interp.EaseOut: x1 = 0; y1 = 0; x2 = 0.58; y2 = 1; break;
                default: x1 = 0.42; y1 = 0; x2 = 0.58; y2 = 1; break;
            }
        }

        /// <summary>The value at x of the cubic Bezier (x0,y0)..(x3,y3); x must be monotone in t (handles are clamped
        /// into the span), solved by bisection to 1e-9 of the span.</summary>
        public static double Cubic(double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3, double x)
        {
            x1 = Math.Min(Math.Max(x1, x0), x3);
            x2 = Math.Min(Math.Max(x2, x0), x3);
            double lo = 0, hi = 1, t = 0.5;
            for (int n = 0; n < 60; n++)
            {
                t = (lo + hi) * 0.5;
                double bx = Bez(x0, x1, x2, x3, t);
                if (Math.Abs(bx - x) < 1e-9 * (x3 - x0)) break;
                if (bx < x) lo = t; else hi = t;
            }
            return Bez(y0, y1, y2, y3, t);
        }

        private static double Bez(double p0, double p1, double p2, double p3, double t)
        {
            double u = 1 - t;
            return u * u * u * p0 + 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t * p3;
        }

        public sealed class Part
        {
            public int Symbol, Folder, Occurrence;
            /// <summary>Index into <see cref="BankTracks.Groups"/>, or -1.</summary>
            public int Group = -1;
            /// <summary>The value of a property that has no keys (the import's first pose).</summary>
            public double[] Base = new double[All.Length];
            public Dictionary<Prop, Track> Tracks = new Dictionary<Prop, Track>();

            public double Value(Prop p, int frame) =>
                Tracks.TryGetValue(p, out Track t) && t.Keys.Count > 0 ? t.Eval(frame) : Base[(int)p];

            public Track Get(Prop p)
            {
                if (!Tracks.TryGetValue(p, out Track t)) Tracks[p] = t = new Track();
                return t;
            }
        }

        public sealed class Group
        {
            public string Name;
            public int Parent = -1;
            public double PivotX, PivotY;
            public Dictionary<Prop, Track> Tracks = new Dictionary<Prop, Track>();

            public double Value(Prop p, int frame)
            {
                if (Tracks.TryGetValue(p, out Track t) && t.Keys.Count > 0) return t.Eval(frame);
                return p == Prop.ScaleX || p == Prop.ScaleY ? 1 : 0;
            }

            public Track Get(Prop p)
            {
                if (!Tracks.TryGetValue(p, out Track t)) Tracks[p] = t = new Track();
                return t;
            }
        }

        public sealed class BankTracks
        {
            public string Name;
            public int RootSymbol;
            public float Rate;
            public int Frames;
            /// <summary>Per frame X, Y, W, H as imported. Bake writes them back; after an edit the caller recomputes
            /// them (KanimCreate.UpdateBounds needs the build).</summary>
            public List<float[]> Bounds = new List<float[]>();
            public List<Part> Parts = new List<Part>();
            public List<Group> Groups = new List<Group>();
            /// <summary>The generated pulse's parameters (KanimPulse.Params.Write), or null when the bank has none.</summary>
            public string Pulse;

            public int KeyCount => Parts.Sum(p => p.Tracks.Values.Sum(t => t.Keys.Count)) + Groups.Sum(g => g.Tracks.Values.Sum(t => t.Keys.Count));
        }

        // ------------------------------------------------------------------ import

        /// <summary>One element's property values (index = Prop). Rot is in (-pi, pi]; the importer unwraps it.</summary>
        public static double[] Values(KanimModel.Element e)
        {
            var v = new double[All.Length];
            var p = DecomposeD(e.M00, e.M10, e.M01, e.M11);
            v[(int)Prop.PosX] = e.M02;
            v[(int)Prop.PosY] = e.M12;
            v[(int)Prop.Rot] = p.angle;
            v[(int)Prop.ScaleX] = p.sx;
            v[(int)Prop.ScaleY] = p.sy;
            v[(int)Prop.Skew] = p.k;
            v[(int)Prop.Opacity] = e.A;
            v[(int)Prop.TintR] = e.R;
            v[(int)Prop.TintG] = e.G;
            v[(int)Prop.TintB] = e.B;
            v[(int)Prop.ImageFrame] = e.Frame;
            v[(int)Prop.Flags] = e.Flags;
            v[(int)Prop.Order] = e.Order;
            v[(int)Prop.Zeros] = ZeroBits(e.M00, 0) | ZeroBits(e.M10, 1) | ZeroBits(e.M01, 2) | ZeroBits(e.M11, 3);
            return v;
        }

        private static int ZeroBits(float f, int bit) => f != 0 ? 0 : (1 << bit) | (Bits(f) < 0 ? 1 << (bit + 4) : 0);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        private struct FloatBits { [System.Runtime.InteropServices.FieldOffset(0)] public float F; [System.Runtime.InteropServices.FieldOffset(0)] public int I; }

        /// <summary>The bits of <paramref name="f"/> (BitConverter.SingleToInt32Bits is not in the game's net472 profile).</summary>
        private static int Bits(float f) => new FloatBits { F = f }.I;

        /// <summary>KanimInterp.Decompose in double (its float version loses the bits a byte-equal bake needs).</summary>
        private static (double sx, double sy, double k, double angle) DecomposeD(float m00, float m10, float m01, float m11)
        {
            double a = m00, b = m10, c = m01, d = m11;
            double sx = Math.Sqrt(a * a + b * b);
            if (sx == 0) return (0, d, c, 0);
            double cs = a / sx, sn = b / sx;
            return (sx, -c * sn + d * cs, c * cs + d * sn, Math.Atan2(sn, cs));
        }

        /// <summary>Imports one bank: one part per (symbol, folder, occurrence) seen in any frame, every property
        /// keyed at every frame the part is in (Linear for continuous, Hold for step), Visible keyed at every frame.</summary>
        public static BankTracks Import(KanimModel.Bank bank)
        {
            var t = new BankTracks { Name = bank.Name, RootSymbol = bank.RootSymbol, Rate = bank.Rate, Frames = bank.Frames.Count };
            var index = new Dictionary<(int, int, int), Part>();
            for (int f = 0; f < bank.Frames.Count; f++)
            {
                KanimModel.Frame fr = bank.Frames[f];
                t.Bounds.Add(new[] { fr.X, fr.Y, fr.W, fr.H });
                var seen = new Dictionary<(int, int), int>();
                var present = new HashSet<Part>();
                for (int i = 0; i < fr.Elements.Count; i++)
                {
                    KanimModel.Element e = fr.Elements[i];
                    seen.TryGetValue((e.Symbol, e.Folder), out int n);
                    seen[(e.Symbol, e.Folder)] = n + 1;
                    if (!index.TryGetValue((e.Symbol, e.Folder, n), out Part p))
                    {
                        p = new Part { Symbol = e.Symbol, Folder = e.Folder, Occurrence = n };
                        index[(e.Symbol, e.Folder, n)] = p;
                        t.Parts.Add(p);
                        double[] first = Values(e);
                        first[(int)Prop.ZOrder] = i;
                        first[(int)Prop.Visible] = 0;
                        Array.Copy(first, p.Base, first.Length);
                        for (int g = 0; g < f; g++) p.Get(Prop.Visible).Set(g, 0, Interp.Hold);
                    }
                    present.Add(p);
                    double[] v = Values(e);
                    v[(int)Prop.ZOrder] = i;
                    v[(int)Prop.Visible] = 1;
                    Track rot = p.Get(Prop.Rot);
                    if (rot.Keys.Count > 0)
                    {
                        double prev = rot.Keys[rot.Keys.Count - 1].Value;
                        double d = v[(int)Prop.Rot] - prev;
                        v[(int)Prop.Rot] = prev + (d - 2 * Math.PI * Math.Round(d / (2 * Math.PI)));
                    }
                    double[] rec = Recompose(v[(int)Prop.ScaleX], v[(int)Prop.ScaleY], v[(int)Prop.Skew], v[(int)Prop.Rot]);
                    float[] m = { e.M00, e.M10, e.M01, e.M11 };
                    for (int j = 0; j < 4; j++)
                        v[(int)Prop.Fix00 + j] = m[j] == 0 || Bits((float)rec[j]) == Bits(m[j]) ? 0 : m[j] - rec[j];
                    foreach (Prop q in All)
                        p.Get(q).Set(f, v[(int)q], IsStep(q) ? Interp.Hold : Interp.Linear);
                }
                foreach (Part p in t.Parts)
                    if (!present.Contains(p)) p.Get(Prop.Visible).Set(f, 0, Interp.Hold);
            }
            return t;
        }

        // ------------------------------------------------------------------ bake

        /// <summary>The 2x3 affine (m00, m10, m01, m11, m02, m12) of group <paramref name="g"/> at a frame, parents
        /// applied: p' = parent( pivot + pos + R S (p - pivot) ).</summary>
        public static double[] GroupAffine(BankTracks t, int g, int frame)
        {
            Group gr = t.Groups[g];
            double rot = gr.Value(Prop.Rot, frame), sx = gr.Value(Prop.ScaleX, frame), sy = gr.Value(Prop.ScaleY, frame);
            double c = Math.Cos(rot), s = Math.Sin(rot);
            double m00 = c * sx, m10 = s * sx, m01 = -s * sy, m11 = c * sy;
            double m02 = gr.PivotX + gr.Value(Prop.PosX, frame) - (m00 * gr.PivotX + m01 * gr.PivotY);
            double m12 = gr.PivotY + gr.Value(Prop.PosY, frame) - (m10 * gr.PivotX + m11 * gr.PivotY);
            double[] m = { m00, m10, m01, m11, m02, m12 };
            return gr.Parent >= 0 && gr.Parent != g ? Mul(GroupAffine(t, gr.Parent, frame), m) : m;
        }

        /// <summary>a x b for 2x3 affines stored (m00, m10, m01, m11, m02, m12).</summary>
        public static double[] Mul(double[] a, double[] b) => new[]
        {
            a[0] * b[0] + a[2] * b[1], a[1] * b[0] + a[3] * b[1],
            a[0] * b[2] + a[2] * b[3], a[1] * b[2] + a[3] * b[3],
            a[0] * b[4] + a[2] * b[5] + a[4], a[1] * b[4] + a[3] * b[5] + a[5],
        };

        /// <summary>R(rot) * [[sx, k], [0, sy]] as (m00, m10, m01, m11), in double.</summary>
        public static double[] Recompose(double sx, double sy, double k, double rot)
        {
            double c = Math.Cos(rot), s = Math.Sin(rot);
            return new[] { sx * c, sx * s, k * c - sy * s, k * s + sy * c };
        }

        public static KanimModel.Element BakeElement(BankTracks t, Part p, int frame)
        {
            double[] r = Recompose(p.Value(Prop.ScaleX, frame), p.Value(Prop.ScaleY, frame), p.Value(Prop.Skew, frame), p.Value(Prop.Rot, frame));
            double[] m = new double[6];
            for (int j = 0; j < 4; j++) m[j] = r[j] + p.Value(Prop.Fix00 + j, frame);
            m[4] = p.Value(Prop.PosX, frame);
            m[5] = p.Value(Prop.PosY, frame);
            if (p.Group >= 0 && p.Group < t.Groups.Count) m = Mul(GroupAffine(t, p.Group, frame), m);
            int zeros = (int)p.Value(Prop.Zeros, frame);
            float Z(double v, int bit) => (zeros & (1 << bit)) == 0 ? (float)v : (zeros & (1 << (bit + 4))) != 0 ? -0f : 0f;
            return new KanimModel.Element
            {
                Symbol = p.Symbol,
                Folder = p.Folder,
                Frame = (int)p.Value(Prop.ImageFrame, frame),
                Flags = (int)p.Value(Prop.Flags, frame),
                A = (float)p.Value(Prop.Opacity, frame),
                R = (float)p.Value(Prop.TintR, frame),
                G = (float)p.Value(Prop.TintG, frame),
                B = (float)p.Value(Prop.TintB, frame),
                M00 = Z(m[0], 0), M10 = Z(m[1], 1), M01 = Z(m[2], 2), M11 = Z(m[3], 3),
                M02 = (float)m[4], M12 = (float)m[5],
                Order = (float)p.Value(Prop.Order, frame),
            };
        }

        /// <summary>Every frame of the bank from its tracks: the visible parts, in ZOrder (ties keep part order).</summary>
        public static KanimModel.Bank Bake(BankTracks t)
        {
            var b = new KanimModel.Bank { Name = t.Name, RootSymbol = t.RootSymbol, Rate = t.Rate };
            for (int f = 0; f < t.Frames; f++)
            {
                float[] bd = f < t.Bounds.Count ? t.Bounds[f] : new float[4];
                var fr = new KanimModel.Frame { X = bd[0], Y = bd[1], W = bd[2], H = bd[3] };
                var on = new List<(double z, int i, Part p)>();
                for (int i = 0; i < t.Parts.Count; i++)
                    if (t.Parts[i].Value(Prop.Visible, f) >= 0.5) on.Add((t.Parts[i].Value(Prop.ZOrder, f), i, t.Parts[i]));
                foreach (var x in on.OrderBy(x => x.z).ThenBy(x => x.i)) fr.Elements.Add(BakeElement(t, x.p, f));
                b.Frames.Add(fr);
            }
            return b;
        }

        // ------------------------------------------------------------------ simplify

        public sealed class Tolerance
        {
            public double Px = 0.25, Deg = 0.25, Percent = 0.5;

            public double Of(Prop p)
            {
                switch (p)
                {
                    case Prop.PosX: case Prop.PosY: return Px;
                    case Prop.Rot: return Deg * Math.PI / 180;
                    default: return Percent / 100;
                }
            }
        }

        /// <summary>Drops keys: a step track keeps only the keys where its value changes (Visible decides where
        /// other tracks are read, so only frames the part is in count); a continuous track keeps the fewest Linear keys
        /// (Douglas-Peucker over the frames the part is in) whose lerp is within tolerance at every such frame.</summary>
        public static void Simplify(BankTracks t, Tolerance tol = null)
        {
            tol = tol ?? new Tolerance();
            foreach (Part p in t.Parts)
            {
                var on = new List<int>();
                for (int f = 0; f < t.Frames; f++) if (p.Value(Prop.Visible, f) >= 0.5) on.Add(f);
                foreach (Prop q in All)
                {
                    if (!p.Tracks.TryGetValue(q, out Track tr) || tr.Keys.Count < 2) continue;
                    var frames = q == Prop.Visible ? Enumerable.Range(0, t.Frames).ToList() : on;
                    if (frames.Count == 0) continue;
                    var samples = frames.Select(f => (f, v: tr.Eval(f))).ToList();
                    var keep = new List<Key>();
                    if (IsStep(q))
                    {
                        for (int i = 0; i < samples.Count; i++)
                            if (i == 0 || !Same(samples[i].v, samples[i - 1].v))
                                keep.Add(new Key { Frame = samples[i].f, Value = samples[i].v, Interp = Interp.Hold });
                    }
                    else
                    {
                        var marks = new bool[samples.Count];
                        marks[0] = marks[samples.Count - 1] = true;
                        Rdp(samples, 0, samples.Count - 1, tol.Of(q), marks);
                        for (int i = 0; i < samples.Count; i++)
                            if (marks[i]) keep.Add(new Key { Frame = samples[i].f, Value = samples[i].v, Interp = Interp.Linear });
                    }
                    tr.Keys = keep;
                }
            }
        }

        private static bool Same(double a, double b) => a.Equals(b) || BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

        private static void Rdp(List<(int f, double v)> s, int a, int b, double tol, bool[] marks)
        {
            if (b - a < 2) return;
            double worst = -1; int at = -1;
            for (int i = a + 1; i < b; i++)
            {
                double t = (double)(s[i].f - s[a].f) / (s[b].f - s[a].f);
                double e = Math.Abs(s[a].v + (s[b].v - s[a].v) * t - s[i].v);
                if (e > worst) { worst = e; at = i; }
            }
            if (worst <= tol) return;
            marks[at] = true;
            Rdp(s, a, at, tol, marks);
            Rdp(s, at, b, tol, marks);
        }

        // ------------------------------------------------------------------ lossless reduce (dope sheet)

        /// <summary>A copy of <paramref name="src"/> with the keys the dope sheet need not show: every part track whose keys
        /// are all Hold or Linear (an import's shape; authored Bezier / ease keys are left as they are) is rebuilt from its
        /// values at the frames the part is in, keeping only the keys that change a baked number. A step track keeps the
        /// frames where its value changes; a constant track one key; Opacity, tint and (ungrouped) position a Linear key
        /// wherever the lerp of the kept neighbours rounds to a different float; rotation, scale and skew (they go through
        /// Recompose) only where the lerp differs in double. So the bake is unchanged by construction, and
        /// <see cref="SameFrames"/> checks it: on any difference the unreduced copy is returned.</summary>
        public static BankTracks Reduced(BankTracks src)
        {
            if (Read(Write(src), out BankTracks t) != null) return src;
            foreach (Part p in t.Parts)
            {
                var on = new List<int>();
                for (int f = 0; f < t.Frames; f++) if (p.Value(Prop.Visible, f) >= 0.5) on.Add(f);
                foreach (Prop q in All)
                {
                    if (!p.Tracks.TryGetValue(q, out Track tr) || tr.Keys.Count < 2) continue;
                    if (tr.Keys.Exists(k => k.Interp != Interp.Hold && k.Interp != Interp.Linear)) continue;
                    List<int> frames = q == Prop.Visible ? Enumerable.Range(0, t.Frames).ToList() : on;
                    if (frames.Count == 0) continue;
                    var s = frames.Select(f => (f, v: tr.Eval(f))).ToList();
                    var keep = new List<Key>();
                    if (s.TrueForAll(x => Same(x.v, s[0].v)))
                        keep.Add(new Key { Frame = s[0].f, Value = s[0].v, Interp = IsStep(q) ? Interp.Hold : Interp.Linear });
                    else if (IsStep(q))
                    {
                        for (int i = 0; i < s.Count; i++)
                            if (i == 0 || !Same(s[i].v, s[i - 1].v)) keep.Add(new Key { Frame = s[i].f, Value = s[i].v, Interp = Interp.Hold });
                    }
                    else
                    {
                        bool asFloat = q == Prop.Opacity || q == Prop.TintR || q == Prop.TintG || q == Prop.TintB
                            || ((q == Prop.PosX || q == Prop.PosY) && p.Group < 0);
                        int a = 0;
                        keep.Add(new Key { Frame = s[0].f, Value = s[0].v, Interp = Interp.Linear });
                        while (a < s.Count - 1)
                        {
                            int b = a + 1;
                            while (b + 1 < s.Count && Spans(s, a, b + 1, asFloat)) b++;
                            keep.Add(new Key { Frame = s[b].f, Value = s[b].v, Interp = Interp.Linear });
                            a = b;
                        }
                    }
                    tr.Keys = keep;
                }
            }
            return SameFrames(Bake(src), Bake(t)) ? t : src;
        }

        /// <summary>True when the Linear key pair s[a], s[b] (evaluated as <see cref="Track.Eval"/> does) gives every sample
        /// between them back: bit-equal as a float when <paramref name="asFloat"/>, else bit-equal in double.</summary>
        private static bool Spans(List<(int f, double v)> s, int a, int b, bool asFloat)
        {
            double span = s[b].f - s[a].f;
            for (int i = a + 1; i < b; i++)
            {
                double v = s[a].v + (s[b].v - s[a].v) * ((s[i].f - s[a].f) / span);
                if (asFloat ? Bits((float)v) != Bits((float)s[i].v) : !Same(v, s[i].v)) return false;
            }
            return true;
        }

        /// <summary>True when two baked banks have the same frames: bounds and every element field bit-equal, in order.</summary>
        public static bool SameFrames(KanimModel.Bank a, KanimModel.Bank b)
        {
            if (a.Frames.Count != b.Frames.Count) return false;
            for (int f = 0; f < a.Frames.Count; f++)
            {
                KanimModel.Frame x = a.Frames[f], y = b.Frames[f];
                if (Bits(x.X) != Bits(y.X) || Bits(x.Y) != Bits(y.Y) || Bits(x.W) != Bits(y.W) || Bits(x.H) != Bits(y.H)) return false;
                if (x.Elements.Count != y.Elements.Count) return false;
                for (int i = 0; i < x.Elements.Count; i++)
                {
                    KanimModel.Element e = x.Elements[i], g = y.Elements[i];
                    if (e.Symbol != g.Symbol || e.Folder != g.Folder || e.Frame != g.Frame || e.Flags != g.Flags) return false;
                    float[] u = { e.A, e.R, e.G, e.B, e.M00, e.M10, e.M01, e.M11, e.M02, e.M12, e.Order };
                    float[] w = { g.A, g.R, g.G, g.B, g.M00, g.M10, g.M01, g.M11, g.M02, g.M12, g.Order };
                    for (int j = 0; j < u.Length; j++) if (Bits(u[j]) != Bits(w[j])) return false;
                }
            }
            return true;
        }

        // ------------------------------------------------------------------ compare

        public sealed class Error
        {
            public double Px, Deg, ScalePercent, ColourPercent;
            public int StepMismatches, ElementCountMismatches, Frames, Elements;

            public override string ToString() => FormattableString.Invariant(
                $"frames {Frames} elements {Elements}: max pos {Px:0.####} px, rot {Deg:0.####} deg, scale/skew {ScalePercent:0.####} %, colour {ColourPercent:0.####} %; step mismatches {StepMismatches}, element-count mismatches {ElementCountMismatches}");
        }

        /// <summary>The largest per-frame difference between two banks, element by element in draw order.</summary>
        public static Error Compare(KanimModel.Bank a, KanimModel.Bank b)
        {
            var e = new Error { Frames = a.Frames.Count };
            if (a.Frames.Count != b.Frames.Count) { e.ElementCountMismatches++; return e; }
            for (int f = 0; f < a.Frames.Count; f++)
            {
                List<KanimModel.Element> x = a.Frames[f].Elements, y = b.Frames[f].Elements;
                if (x.Count != y.Count) { e.ElementCountMismatches++; continue; }
                for (int i = 0; i < x.Count; i++)
                {
                    e.Elements++;
                    KanimModel.Element p = x[i], q = y[i];
                    if (p.Symbol != q.Symbol || p.Folder != q.Folder || p.Frame != q.Frame || p.Flags != q.Flags || !p.Order.Equals(q.Order)) e.StepMismatches++;
                    e.Px = Math.Max(e.Px, Math.Max(Math.Abs(p.M02 - q.M02), Math.Abs(p.M12 - q.M12)));
                    var dp = DecomposeD(p.M00, p.M10, p.M01, p.M11);
                    var dq = DecomposeD(q.M00, q.M10, q.M01, q.M11);
                    double da = dp.angle - dq.angle;
                    da -= 2 * Math.PI * Math.Round(da / (2 * Math.PI));
                    e.Deg = Math.Max(e.Deg, Math.Abs(da) * 180 / Math.PI);
                    e.ScalePercent = Math.Max(e.ScalePercent, 100 * Math.Max(Math.Abs(dp.sx - dq.sx), Math.Max(Math.Abs(dp.sy - dq.sy), Math.Abs(dp.k - dq.k))));
                    e.ColourPercent = Math.Max(e.ColourPercent, 100 * new[] { p.A - q.A, p.R - q.R, p.G - q.G, p.B - q.B }.Max(Math.Abs));
                }
            }
            return e;
        }

        /// <summary>The largest |Skew| of any element in the bank (real shear the import keeps on its own track).</summary>
        public static double MaxSkew(KanimModel.Bank b)
        {
            double m = 0;
            foreach (KanimModel.Frame f in b.Frames)
                foreach (KanimModel.Element e in f.Elements)
                {
                    var d = DecomposeD(e.M00, e.M10, e.M01, e.M11);
                    double s = Math.Max(Math.Abs(d.sx), Math.Abs(d.sy));
                    if (s > 0) m = Math.Max(m, Math.Abs(d.k) / s);
                }
            return m;
        }

        // ------------------------------------------------------------------ text (the project file's tracks section)

        /// <summary>One bank's tracks as text: lines "bank", "bound", "group", "part", "track"; numbers round-trip
        /// ("R"), so Read(Write(t)) bakes the same bytes.</summary>
        public static string Write(BankTracks t)
        {
            var sb = new StringBuilder();
            string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);
            sb.Append("tracks ").Append(t.Pulse == null ? 1 : FormatVersion).Append('\n');
            sb.Append("bank ").Append(Esc(t.Name)).Append(' ').Append(t.RootSymbol).Append(' ').Append(N(t.Rate)).Append(' ').Append(t.Frames).Append('\n');
            if (t.Pulse != null) sb.Append("pulse ").Append(Esc(t.Pulse)).Append('\n');
            foreach (float[] bd in t.Bounds) sb.Append("bound ").Append(string.Join(" ", bd.Select(x => N(x)))).Append('\n');
            void Tracks(Dictionary<Prop, Track> tracks)
            {
                foreach (var kv in tracks.OrderBy(x => x.Key))
                {
                    if (kv.Value.Keys.Count == 0) continue;
                    sb.Append("  track ").Append(kv.Key);
                    foreach (Key k in kv.Value.Keys)
                    {
                        sb.Append(' ').Append(k.Frame).Append(':').Append(N(k.Value)).Append(':').Append((int)k.Interp);
                        if (k.Interp == Interp.Bezier || k.OutDx != 0 || k.OutDy != 0 || k.InDx != 0 || k.InDy != 0)
                            sb.Append(':').Append(N(k.OutDx)).Append(':').Append(N(k.OutDy)).Append(':').Append(N(k.InDx)).Append(':').Append(N(k.InDy));
                    }
                    sb.Append('\n');
                }
            }
            foreach (Group g in t.Groups)
            {
                sb.Append("group ").Append(Esc(g.Name)).Append(' ').Append(g.Parent).Append(' ').Append(N(g.PivotX)).Append(' ').Append(N(g.PivotY)).Append('\n');
                Tracks(g.Tracks);
            }
            foreach (Part p in t.Parts)
            {
                sb.Append("part ").Append(p.Symbol).Append(' ').Append(p.Folder).Append(' ').Append(p.Occurrence).Append(' ').Append(p.Group)
                  .Append(' ').Append(string.Join(",", p.Base.Select(N))).Append('\n');
                Tracks(p.Tracks);
            }
            return sb.ToString();
        }

        /// <summary>Reads <see cref="Write"/>'s text. Null on success, else why (line number).</summary>
        public static string Read(string text, out BankTracks t)
        {
            t = null;
            var r = new BankTracks();
            Dictionary<Prop, Track> current = null;
            string[] lines = text.Replace("\r", "").Split('\n');
            double D(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
            for (int n = 0; n < lines.Length; n++)
            {
                string line = lines[n].Trim();
                if (line.Length == 0) continue;
                string[] w = line.Split(' ');
                try
                {
                    switch (w[0])
                    {
                        case "tracks":
                            int version = int.Parse(w[1], CultureInfo.InvariantCulture);
                            if (version < 1 || version > FormatVersion) return $"line {n + 1}: tracks version {w[1]} (1..{FormatVersion} only)";
                            break;
                        case "bank":
                            r.Name = Unesc(w[1]); r.RootSymbol = int.Parse(w[2], CultureInfo.InvariantCulture);
                            r.Rate = (float)D(w[3]); r.Frames = int.Parse(w[4], CultureInfo.InvariantCulture);
                            break;
                        case "pulse":
                            r.Pulse = Unesc(w[1]);
                            break;
                        case "bound":
                            r.Bounds.Add(new[] { (float)D(w[1]), (float)D(w[2]), (float)D(w[3]), (float)D(w[4]) });
                            break;
                        case "group":
                            var g = new Group { Name = Unesc(w[1]), Parent = int.Parse(w[2], CultureInfo.InvariantCulture), PivotX = D(w[3]), PivotY = D(w[4]) };
                            r.Groups.Add(g); current = g.Tracks;
                            break;
                        case "part":
                            var p = new Part
                            {
                                Symbol = int.Parse(w[1], CultureInfo.InvariantCulture), Folder = int.Parse(w[2], CultureInfo.InvariantCulture),
                                Occurrence = int.Parse(w[3], CultureInfo.InvariantCulture), Group = int.Parse(w[4], CultureInfo.InvariantCulture),
                            };
                            string[] bs = w[5].Split(',');
                            for (int i = 0; i < bs.Length && i < p.Base.Length; i++) p.Base[i] = D(bs[i]);
                            r.Parts.Add(p); current = p.Tracks;
                            break;
                        case "track":
                            if (current == null) return $"line {n + 1}: track before any part or group";
                            if (!Enum.TryParse(w[1], out Prop prop)) return $"line {n + 1}: unknown property {w[1]}";
                            var tr = new Track();
                            for (int i = 2; i < w.Length; i++)
                            {
                                string[] f = w[i].Split(':');
                                var k = new Key { Frame = int.Parse(f[0], CultureInfo.InvariantCulture), Value = D(f[1]), Interp = (Interp)int.Parse(f[2], CultureInfo.InvariantCulture) };
                                if (f.Length >= 7) { k.OutDx = D(f[3]); k.OutDy = D(f[4]); k.InDx = D(f[5]); k.InDy = D(f[6]); }
                                tr.Keys.Add(k);
                            }
                            current[prop] = tr;
                            break;
                        default:
                            return $"line {n + 1}: unknown line {w[0]}";
                    }
                }
                catch (Exception e) when (e is FormatException || e is IndexOutOfRangeException || e is OverflowException)
                {
                    return $"line {n + 1}: {e.Message}";
                }
            }
            if (r.Name == null) return "no bank line";
            t = r;
            return null;
        }

        private static string Esc(string s) => Uri.EscapeDataString(s ?? "");
        private static string Unesc(string s) => Uri.UnescapeDataString(s);

        /// <summary>Every bank of a kanim as one text (the project's livedev-defs/name.tracks): the <see cref="Write"/>
        /// blocks in bank order, each opening with its "tracks" line.</summary>
        public static string WriteAll(IEnumerable<BankTracks> banks) => string.Concat(banks.Select(Write));

        /// <summary>Reads <see cref="WriteAll"/>'s text: one bank per "tracks" block. Null on success, else why.</summary>
        public static string ReadAll(string text, out List<BankTracks> banks)
        {
            banks = null;
            var list = new List<BankTracks>();
            string[] lines = (text ?? "").Replace("\r", "").Split('\n');
            int start = -1;
            for (int n = 0; n <= lines.Length; n++)
            {
                bool head = n < lines.Length && lines[n].StartsWith("tracks ", StringComparison.Ordinal);
                if (n < lines.Length && !head) continue;
                if (start >= 0)
                {
                    string why = Read(string.Join("\n", lines, start, n - start), out BankTracks t);
                    if (why != null) return $"bank {list.Count + 1} (from line {start + 1}): {why}";
                    list.Add(t);
                }
                else if (n > 0 && lines.Take(n).Any(l => l.Trim().Length > 0)) return "text before the first tracks line";
                start = n;
            }
            banks = list;
            return null;
        }
    }
}
