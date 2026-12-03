using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace OniLiveDev
{
    /// <summary>
    /// Interpolates keyed kanim transforms in pure C# using affine decomposition.
    ///
    /// A kanim stores only baked frames. The editor marks some frames of a bank as keys, and Bake fills the
    /// frames strictly between two keys from those two keys. Frames before the first key and after the last
    /// one are left as they are.
    ///
    /// Element matching between two keys: same symbol hash and folder hash, n-th occurrence in draw order.
    /// A matched element is interpolated. An element only the left key has is held (copied) across the
    /// span, and one only the right key has does not appear until that key. The element's symbol frame
    /// number, flags and order are stepped (held from the left key), because an image index is not a value
    /// between two images.
    ///
    /// The 2x2 part of the transform (x' = M00 x + M01 y, y' = M10 x + M11 y, KanimModel.Element) is split as
    /// M = R(angle) * [[sx, k], [0, sy]]: rotation, x scale, y scale and shear. Each part is lerped, the
    /// angle along the shorter way round, and recomposed. Lerping the raw matrix instead would shrink a
    /// limb that turns (a 180 degree turn passes through a zero matrix). Translation and colour are lerped
    /// linearly. The editor uses the standard QR split; every baked frame remains a plain kanim frame.
    ///
    /// The sidecar is <c>&lt;mod&gt;/livedev-keys/&lt;name&gt;.keys.json</c>, outside <c>anim/</c>: the game reads
    /// every <c>anim/*/*</c> folder as a kanim (Mod) and logs "Unhandled asset" for any file
    /// in it that is not a .png or .bytes file (Mod), so a json beside the triplet would warn on every
    /// boot. The game never reads the sidecar.
    /// </summary>
    public static class KanimInterp
    {
        public const int SidecarVersion = 1;
        public const string SidecarDir = "livedev-keys";

        public struct Parts
        {
            public float Sx, Sy, Shear, Angle;
            public override string ToString() => FormattableString.Invariant($"sx {Sx:0.####} sy {Sy:0.####} k {Shear:0.####} a {Angle:0.####}");
        }

        /// <summary>Splits an element's 2x2 transform into rotation, scales and shear.</summary>
        public static Parts Decompose(float m00, float m10, float m01, float m11)
        {
            double sx = Math.Sqrt((double)m00 * m00 + (double)m10 * m10);
            if (sx < 1e-12)
                return new Parts { Sx = 0, Sy = m11, Shear = m01, Angle = 0 };
            double c = m00 / sx, s = m10 / sx;
            return new Parts
            {
                Sx = (float)sx,
                Angle = (float)Math.Atan2(s, c),
                Shear = (float)(m01 * c + m11 * s),
                Sy = (float)(-m01 * s + m11 * c),
            };
        }

        public static void Recompose(Parts p, out float m00, out float m10, out float m01, out float m11)
        {
            double c = Math.Cos(p.Angle), s = Math.Sin(p.Angle);
            m00 = (float)(p.Sx * c);
            m10 = (float)(p.Sx * s);
            m01 = (float)(p.Shear * c - p.Sy * s);
            m11 = (float)(p.Shear * s + p.Sy * c);
        }

        public static float Lerp(float a, float b, float t) => a + (b - a) * t;

        /// <summary>The angle from a to b along the shorter way round, at t.</summary>
        public static float LerpAngle(float a, float b, float t)
        {
            double d = b - a;
            d -= 2 * Math.PI * Math.Floor((d + Math.PI) / (2 * Math.PI));
            return (float)(a + d * t);
        }

        /// <summary>One element between its pose in two keys.</summary>
        public static KanimModel.Element LerpElement(KanimModel.Element a, KanimModel.Element b, float t)
        {
            KanimModel.Element o = a.Clone();
            Parts pa = Decompose(a.M00, a.M10, a.M01, a.M11), pb = Decompose(b.M00, b.M10, b.M01, b.M11);
            var p = new Parts
            {
                Sx = Lerp(pa.Sx, pb.Sx, t),
                Sy = Lerp(pa.Sy, pb.Sy, t),
                Shear = Lerp(pa.Shear, pb.Shear, t),
                Angle = LerpAngle(pa.Angle, pb.Angle, t),
            };
            Recompose(p, out o.M00, out o.M10, out o.M01, out o.M11);
            o.M02 = Lerp(a.M02, b.M02, t);
            o.M12 = Lerp(a.M12, b.M12, t);
            o.A = Lerp(a.A, b.A, t);
            o.B = Lerp(a.B, b.B, t);
            o.G = Lerp(a.G, b.G, t);
            o.R = Lerp(a.R, b.R, t);
            return o;
        }

        /// <summary>For each element of <paramref name="a"/>, the index of its match in <paramref name="b"/>
        /// (same symbol + folder, same occurrence number), or -1.</summary>
        public static int[] Match(KanimModel.Frame a, KanimModel.Frame b)
        {
            var seen = new Dictionary<(int, int), int>();
            var match = new int[a.Elements.Count];
            for (int i = 0; i < a.Elements.Count; i++)
            {
                KanimModel.Element e = a.Elements[i];
                var key = (e.Symbol, e.Folder);
                seen.TryGetValue(key, out int n);
                seen[key] = n + 1;
                match[i] = -1;
                int found = 0;
                for (int j = 0; j < b.Elements.Count; j++)
                {
                    if (b.Elements[j].Symbol != e.Symbol || b.Elements[j].Folder != e.Folder) continue;
                    if (found++ == n) { match[i] = j; break; }
                }
            }
            return match;
        }

        /// <summary>A whole frame between two key frames (elements in the left key's draw order).</summary>
        public static KanimModel.Frame LerpFrame(KanimModel.Frame a, KanimModel.Frame b, float t)
        {
            var o = new KanimModel.Frame { X = a.X, Y = a.Y, W = a.W, H = a.H };
            int[] match = Match(a, b);
            for (int i = 0; i < a.Elements.Count; i++)
                o.Elements.Add(match[i] < 0 ? a.Elements[i].Clone() : LerpElement(a.Elements[i], b.Elements[match[i]], t));
            return o;
        }

        /// <summary>Rewrites every frame of bank <paramref name="bank"/> strictly between two consecutive keys,
        /// then the frame bounds of the anim. Keys are frame indices in that bank, ascending, no repeats. Null on
        /// success, else why (nothing changed).</summary>
        public static string Bake(KanimModel.Build build, KanimModel.Anim anim, string bank, IList<int> keys, out int baked)
        {
            baked = 0;
            KanimModel.Bank b = anim.Banks.FirstOrDefault(x => x.Name == bank);
            if (b == null) return $"no bank {bank}";
            for (int i = 0; i < keys.Count; i++)
            {
                if (keys[i] < 0 || keys[i] >= b.Frames.Count) return $"key {keys[i]} is outside bank {bank} (0..{b.Frames.Count - 1})";
                if (i > 0 && keys[i] <= keys[i - 1]) return "keys must be ascending with no repeats";
            }
            var made = new List<(int at, KanimModel.Frame f)>();
            for (int i = 0; i + 1 < keys.Count; i++)
            {
                int k0 = keys[i], k1 = keys[i + 1];
                for (int f = k0 + 1; f < k1; f++)
                    made.Add((f, LerpFrame(b.Frames[k0], b.Frames[k1], (float)(f - k0) / (k1 - k0))));
            }
            foreach ((int at, KanimModel.Frame f) in made) b.Frames[at] = f;
            baked = made.Count;
            if (baked > 0) KanimCreate.UpdateBounds(build, anim);
            return null;
        }

        // ---- sidecar: { "version": 1, "kanim": "<name>", "banks": [ { "name": "<bank>", "keys": [0, 4, 8] } ] }

        public sealed class Keys
        {
            public string Kanim;
            public List<(string bank, List<int> keys)> Banks = new List<(string, List<int>)>();

            public List<int> Of(string bank)
            {
                foreach (var e in Banks) if (e.bank == bank) return e.keys;
                return null;
            }

            public void Set(string bank, IEnumerable<int> keys)
            {
                List<int> sorted = keys.Distinct().OrderBy(k => k).ToList();
                for (int i = 0; i < Banks.Count; i++)
                    if (Banks[i].bank == bank) { Banks[i] = (bank, sorted); return; }
                Banks.Add((bank, sorted));
            }
        }

        public static string SidecarPath(string modRoot, string kanim) => Path.Combine(modRoot, SidecarDir, kanim + ".keys.json");

        public static string Write(Keys k)
        {
            var sb = new StringBuilder();
            sb.Append("{\n  \"version\": ").Append(SidecarVersion).Append(",\n  \"kanim\": ");
            Quote(sb, k.Kanim ?? "");
            sb.Append(",\n  \"banks\": [");
            for (int i = 0; i < k.Banks.Count; i++)
            {
                sb.Append(i == 0 ? "\n    { \"name\": " : ",\n    { \"name\": ");
                Quote(sb, k.Banks[i].bank);
                sb.Append(", \"keys\": [").Append(string.Join(", ", k.Banks[i].keys.Select(x => x.ToString(CultureInfo.InvariantCulture)))).Append("] }");
            }
            sb.Append(k.Banks.Count > 0 ? "\n  ]\n}\n" : "]\n}\n");
            return sb.ToString();
        }

        /// <summary>Reads a sidecar written by <see cref="Write"/> (any whitespace, keys in any order, unknown
        /// fields refused). Null on success, else why.</summary>
        public static string Read(string text, out Keys keys)
        {
            keys = null;
            var p = new Parser(text);
            try
            {
                var k = new Keys();
                int version = -1;
                p.Expect('{');
                bool first = true;
                while (!p.TryEat('}'))
                {
                    if (!first) p.Expect(',');
                    first = false;
                    string field = p.String();
                    p.Expect(':');
                    switch (field)
                    {
                        case "version": version = p.Int(); break;
                        case "kanim": k.Kanim = p.String(); break;
                        case "banks":
                            p.Expect('[');
                            bool firstBank = true;
                            while (!p.TryEat(']'))
                            {
                                if (!firstBank) p.Expect(',');
                                firstBank = false;
                                string name = null;
                                List<int> list = null;
                                p.Expect('{');
                                bool firstField = true;
                                while (!p.TryEat('}'))
                                {
                                    if (!firstField) p.Expect(',');
                                    firstField = false;
                                    string bf = p.String();
                                    p.Expect(':');
                                    if (bf == "name") name = p.String();
                                    else if (bf == "keys")
                                    {
                                        list = new List<int>();
                                        p.Expect('[');
                                        bool firstKey = true;
                                        while (!p.TryEat(']'))
                                        {
                                            if (!firstKey) p.Expect(',');
                                            firstKey = false;
                                            list.Add(p.Int());
                                        }
                                    }
                                    else throw new FormatException($"unknown bank field \"{bf}\"");
                                }
                                if (name == null || list == null) throw new FormatException("a bank needs name and keys");
                                k.Set(name, list);
                            }
                            break;
                        default: throw new FormatException($"unknown field \"{field}\"");
                    }
                }
                p.End();
                if (version != SidecarVersion) return $"sidecar version {version}, this host reads {SidecarVersion}";
                keys = k;
                return null;
            }
            catch (FormatException e) { return $"sidecar: {e.Message} at char {p.At}"; }
        }

        private static void Quote(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            sb.Append('"');
        }

        private sealed class Parser
        {
            private readonly string s;
            public int At;
            public Parser(string text) { s = text ?? ""; }

            private void Ws() { while (At < s.Length && char.IsWhiteSpace(s[At])) At++; }

            public bool TryEat(char c) { Ws(); if (At < s.Length && s[At] == c) { At++; return true; } return false; }

            public void Expect(char c) { if (!TryEat(c)) throw new FormatException($"expected '{c}'"); }

            public void End() { Ws(); if (At != s.Length) throw new FormatException("text after the closing brace"); }

            public int Int()
            {
                Ws();
                int start = At;
                if (At < s.Length && s[At] == '-') At++;
                while (At < s.Length && char.IsDigit(s[At])) At++;
                if (!int.TryParse(s.Substring(start, At - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v))
                    throw new FormatException("expected an integer");
                return v;
            }

            public string String()
            {
                Expect('"');
                var sb = new StringBuilder();
                while (true)
                {
                    if (At >= s.Length) throw new FormatException("unterminated string");
                    char c = s[At++];
                    if (c == '"') return sb.ToString();
                    if (c != '\\') { sb.Append(c); continue; }
                    if (At >= s.Length) throw new FormatException("unterminated escape");
                    char e = s[At++];
                    switch (e)
                    {
                        case '"': case '\\': case '/': sb.Append(e); break;
                        case 'n': sb.Append('\n'); break;
                        case 't': sb.Append('\t'); break;
                        case 'r': sb.Append('\r'); break;
                        case 'u':
                            if (At + 4 > s.Length || !int.TryParse(s.Substring(At, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int u))
                                throw new FormatException("bad \\u escape");
                            sb.Append((char)u);
                            At += 4;
                            break;
                        default: throw new FormatException($"bad escape \\{e}");
                    }
                }
            }
        }
    }
}
