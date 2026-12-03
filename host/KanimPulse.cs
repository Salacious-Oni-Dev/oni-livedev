using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace OniLiveDev
{
    /// <summary>
    /// Generates the game's whimsical pulse as keys on the property-track model.
    /// The generated keys can be edited and baked with the other animation tracks.
    /// </summary>
    public static class KanimPulse
    {
        public const string GroupPrefix = "pulse:";

        public enum Wave { Triangle, Sine, Breathe, Thump, Bob }

        public enum PartClass { Normal, Counter, Vibrate, ScaleOnly, Locked }

        public sealed class PartSetting
        {
            public int Symbol, Folder, Occurrence;
            public PartClass Class;
            public double Multiplier = 1;
            /// <summary>Fraction of a beat, 0..1: the part's pulse starts this much later.</summary>
            public double Phase;
        }

        public sealed class Params
        {
            public Wave Wave = Wave.Triangle;
            /// <summary>Kanim pixels; default the kanim origin (0, 0) = the building's ground centre. Stock pivots are
            /// the artist's: algae_distillery squashes about (-120, -2), so the studio sets a custom point.</summary>
            public double AnchorX, AnchorY;
            /// <summary>Squash depth at the deepest frame: sy = 1 - Squash (0.02 = vanilla).</summary>
            public double Squash = 0.02;
            /// <summary>sx gain at the deepest frame; NaN = volume-preserving (sx = 1 / sy), 0 = sy only.</summary>
            public double Stretch = double.NaN;
            public int Beats = 1;
            /// <summary>Triangle: fraction of the active beat spent going down (vanilla 14/30).</summary>
            public double Out = 14.0 / 30;
            /// <summary>Fraction of each beat held at rest before the wave starts.</summary>
            public double Rest;
            /// <summary>Counter-phase parts: their squash = Squash * CounterGain (negative = stretch while the rig squashes).</summary>
            public double CounterGain = -2;
            /// <summary>Bob: the rig moves up this many pixels at the top of the beat.</summary>
            public double BobPx = 3;
            public double VibratePx = 0.6;
            public int VibratePeriod = 2;
            public bool Flatten;
            public List<PartSetting> Parts = new List<PartSetting>();

            public PartSetting For(KanimTracks.Part p) =>
                Parts.FirstOrDefault(s => s.Symbol == p.Symbol && s.Folder == p.Folder && s.Occurrence == p.Occurrence);

            public PartSetting Set(KanimTracks.Part p, PartClass c, double multiplier = 1, double phase = 0)
            {
                PartSetting s = For(p);
                if (s == null) Parts.Add(s = new PartSetting { Symbol = p.Symbol, Folder = p.Folder, Occurrence = p.Occurrence });
                s.Class = c; s.Multiplier = multiplier; s.Phase = phase;
                return s;
            }

            /// <summary>One line, "key=value" words; <see cref="Parse"/> reads it back.</summary>
            public string Write()
            {
                string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);
                var sb = new StringBuilder();
                sb.Append("wave=").Append(Wave).Append(" ax=").Append(N(AnchorX)).Append(" ay=").Append(N(AnchorY))
                  .Append(" squash=").Append(N(Squash)).Append(" stretch=").Append(N(Stretch)).Append(" beats=").Append(Beats)
                  .Append(" out=").Append(N(Out)).Append(" rest=").Append(N(Rest)).Append(" counter=").Append(N(CounterGain))
                  .Append(" bob=").Append(N(BobPx)).Append(" vib=").Append(N(VibratePx)).Append(" vibperiod=").Append(VibratePeriod)
                  .Append(" flatten=").Append(Flatten ? 1 : 0);
                foreach (PartSetting s in Parts)
                    sb.Append(" part=").Append(s.Symbol).Append(',').Append(s.Folder).Append(',').Append(s.Occurrence).Append(',')
                      .Append(s.Class).Append(',').Append(N(s.Multiplier)).Append(',').Append(N(s.Phase));
                return sb.ToString();
            }

            /// <summary>Reads <see cref="Write"/>'s line. Null on success, else why.</summary>
            public static string Parse(string text, out Params p)
            {
                p = null;
                var r = new Params();
                double D(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
                int I(string s) => int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture);
                foreach (string w in (text ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = w.IndexOf('=');
                    if (eq <= 0) return $"word '{w}' is not key=value";
                    string k = w.Substring(0, eq), v = w.Substring(eq + 1);
                    try
                    {
                        switch (k)
                        {
                            case "wave": if (!Enum.TryParse(v, out r.Wave)) return $"unknown wave {v}"; break;
                            case "ax": r.AnchorX = D(v); break;
                            case "ay": r.AnchorY = D(v); break;
                            case "squash": r.Squash = D(v); break;
                            case "stretch": r.Stretch = D(v); break;
                            case "beats": r.Beats = I(v); break;
                            case "out": r.Out = D(v); break;
                            case "rest": r.Rest = D(v); break;
                            case "counter": r.CounterGain = D(v); break;
                            case "bob": r.BobPx = D(v); break;
                            case "vib": r.VibratePx = D(v); break;
                            case "vibperiod": r.VibratePeriod = I(v); break;
                            case "flatten": r.Flatten = v == "1"; break;
                            case "part":
                                string[] f = v.Split(',');
                                if (f.Length != 6) return $"part '{v}' needs 6 fields";
                                var s = new PartSetting { Symbol = I(f[0]), Folder = I(f[1]), Occurrence = I(f[2]), Multiplier = D(f[4]), Phase = D(f[5]) };
                                if (!Enum.TryParse(f[3], out s.Class)) return $"unknown part class {f[3]}";
                                r.Parts.Add(s);
                                break;
                            default: return $"unknown key {k}";
                        }
                    }
                    catch (Exception e) when (e is FormatException || e is OverflowException)
                    {
                        return $"{k}: {e.Message}";
                    }
                }
                p = r;
                return null;
            }

            public Params Clone()
            {
                Parse(Write(), out Params c);
                return c;
            }
        }

        /// <summary>Preset names, in menu order.</summary>
        public static readonly string[] PresetNames = { "vanilla", "heavy", "multibeat", "thump", "restsine", "breath", "bob" };

        /// <summary>A preset for a bank of <paramref name="frames"/> frames. The beats follow the loop length (the
        /// survey's beat lengths); the amplitude does not follow the building's height (survey summary 4).</summary>
        public static Params Preset(string name, int frames)
        {
            int Beats(double beatFrames) => Math.Max(1, (int)Math.Round(frames / beatFrames));
            switch (name)
            {
                // algae_distillery: 30 f, 14/16 linear, sy 0.983, sx*sy ~1.
                case "vanilla": return new Params { Wave = Wave.Triangle, Squash = 0.017, Out = 14.0 / 30, Beats = Beats(30) };
                // fertilizer_maker: 60 f, 28/32, sy 0.946, sx 1.000.
                case "heavy": return new Params { Wave = Wave.Triangle, Squash = 0.054, Stretch = 0, Out = 28.0 / 60, Beats = Beats(60) };
                // metalrefinery: 6 beats in 45 f (4 down / 3-4 up), sy 0.981.
                case "multibeat": return new Params { Wave = Wave.Triangle, Squash = 0.019, Out = 4 / 7.5, Beats = Beats(7.5) };
                // desalinator: 5 beats of 11 in 55, ease-in 4 then decay 7, sy 0.961.
                case "thump": return new Params { Wave = Wave.Thump, Squash = 0.039, Beats = Beats(11) };
                // oilrefinery: 2 beats in 90, 23 rest then 11/11 sine, sy 0.980.
                case "restsine": return new Params { Wave = Wave.Sine, Squash = 0.02, Rest = 23.0 / 45, Beats = Beats(45) };
                // kiln: one slow breath of 121 f, sy 0.900 (kiln hangs from its top; anchor stays the ground here).
                case "breath": return new Params { Wave = Wave.Sine, Squash = 0.1, Beats = 1 };
                case "bob": return new Params { Wave = Wave.Bob, Squash = 0, BobPx = 3, Beats = Beats(30) };
                default: return null;
            }
        }

        public static bool IsGenerated(KanimTracks.Group g) => g.Name != null && g.Name.StartsWith(GroupPrefix, StringComparison.Ordinal);

        /// <summary>Takes the generated pulse out of the bank: the "pulse:" groups go, parts and user groups that
        /// hung from them hang from nothing again, the other group indices are renumbered. Part keys stay.</summary>
        public static void Remove(KanimTracks.BankTracks t)
        {
            var map = new int[t.Groups.Count];
            var kept = new List<KanimTracks.Group>();
            for (int i = 0; i < t.Groups.Count; i++)
            {
                if (IsGenerated(t.Groups[i])) map[i] = -1;
                else { map[i] = kept.Count; kept.Add(t.Groups[i]); }
            }
            int Map(int g) => g >= 0 && g < map.Length ? map[g] : -1;
            foreach (KanimTracks.Group g in kept) g.Parent = Map(g.Parent);
            foreach (KanimTracks.Part p in t.Parts) p.Group = Map(p.Group);
            t.Groups = kept;
            t.Pulse = null;
        }

        /// <summary>The beat's normalised keys (time 0..1 within the beat, w 0 = rest, 1 = deepest) and each segment's interp.</summary>
        private static (double at, double w, KanimTracks.Interp i)[] Shape(Params p)
        {
            var L = KanimTracks.Interp.Linear;
            switch (p.Wave)
            {
                case Wave.Triangle: return new[] { (0.0, 0.0, L), (Clamp01(p.Out), 1.0, L) };
                case Wave.Thump: return new[] { (0.0, 0.0, KanimTracks.Interp.EaseIn), (4.0 / 11, 1.0, KanimTracks.Interp.EaseOut) };
                case Wave.Breathe:
                    return new[] { (0.0, 0.0, KanimTracks.Interp.EaseInOut), (0.45, 1.0, KanimTracks.Interp.EaseInOut), (0.8, -0.2, KanimTracks.Interp.EaseInOut) };
                default: return new[] { (0.0, 0.0, KanimTracks.Interp.EaseInOut), (0.5, 1.0, KanimTracks.Interp.EaseInOut) };
            }
        }

        private static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;

        /// <summary>Keys value = rest + delta * w(frame) on <paramref name="tr"/> for every beat that can reach a frame
        /// of the bank, the whole pattern <paramref name="phase"/> of a beat later.</summary>
        private static void AddWave(KanimTracks.Track tr, Params p, int frames, double rest, double delta, double phase)
        {
            int beats = Math.Max(1, p.Beats);
            double beat = (double)frames / beats;
            int shift = (int)Math.Round(Clamp01(phase) * beat);
            int Edge(int k) => (int)Math.Floor(k * beat + 0.5) + shift;
            var shape = Shape(p);
            for (int k = -1; k <= beats; k++)
            {
                int a = Edge(k), b = Edge(k + 1);
                if (b <= a) continue;
                int start = a + (int)Math.Round(Clamp01(p.Rest) * (b - a));
                if (start >= b) start = b - 1;
                if (start > a) tr.Set(a, rest, KanimTracks.Interp.Hold);
                int prev = int.MinValue;
                foreach (var (at, w, interp) in shape)
                {
                    int f = start + (int)Math.Round(at * (b - start));
                    if (f <= prev || f >= b) continue;
                    tr.Set(f, rest + delta * w, interp);
                    prev = f;
                }
                tr.Set(b, rest, KanimTracks.Interp.Linear);
            }
            Trim(tr, frames);
        }

        /// <summary>Drops the keys no frame of the bank reaches: those before the last key at or before frame 0 and
        /// after the first key at or after the last frame (the beats before and after the bank exist only so a
        /// phase shift can wrap).</summary>
        private static void Trim(KanimTracks.Track tr, int frames)
        {
            int lo = 0, hi = tr.Keys.Count - 1;
            for (int i = 0; i < tr.Keys.Count; i++) if (tr.Keys[i].Frame <= 0) lo = i;
            for (int i = tr.Keys.Count - 1; i >= 0; i--) if (tr.Keys[i].Frame >= frames - 1) hi = i;
            if (hi >= lo) tr.Keys = tr.Keys.GetRange(lo, hi - lo + 1);
        }

        /// <summary>A pulse group's tracks at <paramref name="gain"/> x the rig's motion: squash (sy = 1 - Squash *
        /// gain * w, sx by Stretch) or, for Bob, a rise of BobPx * gain.</summary>
        private static KanimTracks.Group SquashGroup(string name, Params p, int frames, double gain, double phase, double px, double py)
        {
            var g = new KanimTracks.Group { Name = GroupPrefix + name, PivotX = px, PivotY = py };
            if (p.Wave == Wave.Bob)
            {
                // Kanim y grows downwards (parts above the ground sit at negative y), so up is negative.
                if (p.BobPx * gain != 0) AddWave(g.Get(KanimTracks.Prop.PosY), p, frames, 0, -p.BobPx * gain, phase);
                return g;
            }
            double squash = p.Squash * gain;
            if (squash == 0) return g;
            AddWave(g.Get(KanimTracks.Prop.ScaleY), p, frames, 1, -squash, phase);
            double sx = double.IsNaN(p.Stretch) ? 1 / (1 - squash) - 1 : p.Stretch * gain;
            if (sx != 0) AddWave(g.Get(KanimTracks.Prop.ScaleX), p, frames, 1, sx, phase);
            return g;
        }

        /// <summary>Writes the pulse <paramref name="p"/> into the bank as group keys (removing any earlier generated
        /// pulse first). Null on success, else why (the bank is then left with no generated pulse and its part keys
        /// as they were: Flatten runs only once every part has its group).</summary>
        public static string Generate(KanimTracks.BankTracks t, Params p)
        {
            Remove(t);
            if (t.Frames < 2) return "the bank has fewer than 2 frames";
            if (p.Beats < 1 || p.Beats * 2 > t.Frames) return $"beats {p.Beats} does not fit {t.Frames} frames (1..{t.Frames / 2})";
            if (p.Squash <= -1 || p.Squash >= 1) return $"squash {p.Squash} is outside -1..1";
            if (p.VibratePeriod < 2) return "vibrate period must be 2 frames or more";

            int firstNew = t.Groups.Count;
            int Add(KanimTracks.Group g) { t.Groups.Add(g); return t.Groups.Count - 1; }
            int rig = Add(SquashGroup("rig", p, t.Frames, 1, 0, p.AnchorX, p.AnchorY));
            var cache = new Dictionary<string, int>();
            int Cached(string key, Func<KanimTracks.Group> make)
            {
                if (!cache.TryGetValue(key, out int g)) cache[key] = g = Add(make());
                return g;
            }
            string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);

            foreach (KanimTracks.Part part in t.Parts)
            {
                PartSetting s = p.For(part);
                PartClass c = s?.Class ?? PartClass.Normal;
                double m = s?.Multiplier ?? 1, ph = s?.Phase ?? 0;
                int target;
                switch (c)
                {
                    case PartClass.Locked: continue;
                    case PartClass.Normal:
                        target = m == 1 && ph == 0 ? rig
                            : Cached($"normal {N(m)} {N(ph)}", () => SquashGroup($"normal {N(m)} {N(ph)}", p, t.Frames, m, ph, p.AnchorX, p.AnchorY));
                        break;
                    case PartClass.Counter:
                        target = Cached($"counter {N(m)} {N(ph)}", () => SquashGroup($"counter {N(m)} {N(ph)}", p, t.Frames, p.CounterGain * m, ph, p.AnchorX, p.AnchorY));
                        break;
                    case PartClass.ScaleOnly:
                        // About the part's own origin, so it scales in place (no translation).
                        double px = part.Value(KanimTracks.Prop.PosX, 0), py = part.Value(KanimTracks.Prop.PosY, 0);
                        target = Add(SquashGroup($"scaleonly {part.Symbol} {part.Folder} {part.Occurrence}", p, t.Frames, m, ph, px, py));
                        break;
                    default:
                        target = Cached($"vibrate {N(m)} {N(ph)}", () =>
                        {
                            var g = new KanimTracks.Group { Name = $"{GroupPrefix}vibrate {N(m)} {N(ph)}", Parent = rig, PivotX = p.AnchorX, PivotY = p.AnchorY };
                            KanimTracks.Track tr = g.Get(KanimTracks.Prop.PosY);
                            double half = p.VibratePeriod / 2.0;
                            int shift = (int)Math.Round(Clamp01(ph) * p.VibratePeriod);
                            for (int j = -2; j * half <= t.Frames + p.VibratePeriod; j++)
                                tr.Set((int)Math.Floor(j * half + 0.5) + shift, ((j & 1) == 0 ? 1 : -1) * p.VibratePx * m, KanimTracks.Interp.Linear);
                            Trim(tr, t.Frames);
                            return g;
                        });
                        break;
                }
                if (part.Group < 0) { part.Group = target; continue; }
                // A part in the selected group: the top of that chain hangs from the pulse group.
                int top = part.Group, guard = 0;
                while (t.Groups[top].Parent >= 0 && t.Groups[top].Parent < firstNew && guard++ < 64) top = t.Groups[top].Parent;
                int had = t.Groups[top].Parent;
                if (had >= firstNew && had != target)
                {
                    string user = t.Groups[top].Name;
                    Remove(t);
                    return $"parts of group '{user}' are set to different pulse classes; one group follows one pulse";
                }
                t.Groups[top].Parent = target;
            }
            if (p.Flatten)
                foreach (KanimTracks.Part part in t.Parts)
                {
                    if ((p.For(part)?.Class ?? PartClass.Normal) == PartClass.Locked) continue;
                    foreach (KanimTracks.Prop q in KanimTracks.Transform.Concat(new[] { KanimTracks.Prop.Skew }))
                        if (part.Tracks.TryGetValue(q, out KanimTracks.Track tr) && tr.Keys.Count > 0)
                        {
                            part.Base[(int)q] = tr.Eval(0);
                            part.Tracks.Remove(q);
                        }
                }

            t.Pulse = p.Write();
            return null;
        }
    }
}
