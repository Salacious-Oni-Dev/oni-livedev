using System;
using System.Collections.Generic;
using System.Linq;

namespace OniLiveDev
{
    /// <summary>
    /// Changes a kanim's structure on the KanimModel: a new kanim, an empty bank, and add/remove of symbols, symbol
    /// frames, anim frames and elements. Pure C#, no game types, so tests/kanim-roundtrip runs it offline.
    ///
    /// A symbol's path and every element's folder are the symbol's own name hash; a bank's
    /// root symbol is its own name hash; a symbol frame is (sourceFrameNum, duration 1) and an element
    /// names it by that sourceFrameNum; the build's name table holds the symbol names, the anim's the
    /// bank and symbol names; the frame rate is 1000/33 (30.30303). Each op returns null on success, else
    /// why, and leaves the model unchanged on a refusal.
    /// </summary>
    public static class KanimCreate
    {
        /// <summary>The rate every shipped bank has: 30.303030014038086 as a float.</summary>
        public const float Rate = 1000f / 33f;

        /// <summary>A new kanim: an empty BILD 10 build named <paramref name="name"/> and an ANIM 5 with
        /// one bank of one empty frame.</summary>
        public static string New(string name, string bank, out KanimModel.Build build, out KanimModel.Anim anim)
        {
            build = null;
            anim = null;
            if (string.IsNullOrEmpty(name)) return "a kanim needs a name";
            if (string.IsNullOrEmpty(bank)) return "a bank needs a name";
            build = new KanimModel.Build { Version = 10, Name = name };
            anim = new KanimModel.Anim();
            return NewBank(anim, bank, 1);
        }

        // ------------------------------------------------------------ symbols (build side)

        /// <summary>Adds symbol <paramref name="name"/> with one frame of <paramref name="w"/> x
        /// <paramref name="h"/> kanim units, centred on the origin, on page <paramref name="page"/>. Its UV
        /// rectangle is left empty for the atlas packer (KanimAtlas).</summary>
        public static string AddSymbol(KanimModel.Build build, KanimModel.Anim anim, string name, float w, float h, int page = 0)
        {
            if (string.IsNullOrEmpty(name)) return "a symbol needs a name";
            int hash = KanimModel.Hash(name);
            if (build.Symbols.Any(s => s.Hash == hash)) return $"symbol {name} exists";
            if (w <= 0 || h <= 0) return "a symbol frame needs a positive size";
            build.Symbols.Add(new KanimModel.Symbol
            {
                Hash = hash,
                Path = build.Version > 9 ? hash : 0,
                Frames = { new KanimModel.SymbolFrame { SourceFrameNum = 0, Duration = 1, ImageIdx = page, W = w, H = h } },
            });
            Name(build.Hashes, name);
            Name(anim.Hashes, name);
            return null;
        }

        /// <summary>Removes symbol <paramref name="name"/> and every element that draws it.</summary>
        public static string RemoveSymbol(KanimModel.Build build, KanimModel.Anim anim, string name)
        {
            int hash = KanimModel.Hash(name);
            int at = build.Symbols.FindIndex(s => s.Hash == hash);
            if (at < 0) return $"no symbol {name}";
            build.Symbols.RemoveAt(at);
            foreach (KanimModel.Frame f in anim.Banks.SelectMany(b => b.Frames))
                f.Elements.RemoveAll(e => e.Symbol == hash);
            build.Hashes.RemoveAll(h => h.Hash == hash);
            if (!anim.Banks.Any(b => b.RootSymbol == hash))
                anim.Hashes.RemoveAll(h => h.Hash == hash);
            return null;
        }

        /// <summary>Adds a frame to symbol <paramref name="name"/>, numbered one past its last; returns
        /// that frame number in <paramref name="frameNum"/>. Size and page copy the symbol's last frame
        /// unless given.</summary>
        public static string AddSymbolFrame(KanimModel.Build build, string name, out int frameNum, float w = 0, float h = 0)
        {
            frameNum = -1;
            KanimModel.Symbol s = Find(build, name);
            if (s == null) return $"no symbol {name}";
            KanimModel.SymbolFrame last = s.Frames.Count > 0 ? s.Frames[s.Frames.Count - 1] : null;
            frameNum = s.Frames.Count == 0 ? 0 : s.Frames.Max(f => f.SourceFrameNum + f.Duration);
            var nf = new KanimModel.SymbolFrame
            {
                SourceFrameNum = frameNum,
                Duration = 1,
                ImageIdx = last?.ImageIdx ?? 0,
                W = w > 0 ? w : last?.W ?? 1,
                H = h > 0 ? h : last?.H ?? 1,
                X = last?.X ?? 0,
                Y = last?.Y ?? 0,
            };
            s.Frames.Add(nf);
            return null;
        }

        /// <summary>Removes frame <paramref name="frameNum"/> of symbol <paramref name="name"/> and every
        /// element that draws it. The last frame of a symbol cannot be removed (remove the symbol).</summary>
        public static string RemoveSymbolFrame(KanimModel.Build build, KanimModel.Anim anim, string name, int frameNum)
        {
            KanimModel.Symbol s = Find(build, name);
            if (s == null) return $"no symbol {name}";
            int at = s.Frames.FindIndex(f => f.SourceFrameNum == frameNum);
            if (at < 0) return $"symbol {name} has no frame {frameNum}";
            if (s.Frames.Count == 1) return $"frame {frameNum} is the only frame of {name}: remove the symbol";
            s.Frames.RemoveAt(at);
            foreach (KanimModel.Frame f in anim.Banks.SelectMany(b => b.Frames))
                f.Elements.RemoveAll(e => e.Symbol == s.Hash && e.Frame == frameNum);
            return null;
        }

        // ------------------------------------------------------------ banks and frames (anim side)

        /// <summary>A new bank <paramref name="name"/> of <paramref name="frames"/> empty frames.</summary>
        public static string NewBank(KanimModel.Anim anim, string name, int frames = 1)
        {
            if (string.IsNullOrEmpty(name)) return "a bank needs a name";
            int hash = KanimModel.Hash(name);
            if (anim.Banks.Any(b => b.RootSymbol == hash || b.Name == name)) return $"bank {name} exists";
            if (frames < 1) return "a bank needs at least one frame";
            var bank = new KanimModel.Bank { Name = name, RootSymbol = hash, Rate = Rate };
            for (int k = 0; k < frames; k++) bank.Frames.Add(new KanimModel.Frame());
            anim.Banks.Add(bank);
            Name(anim.Hashes, name);
            anim.MaxVisSymbolFrames = Math.Max(anim.MaxVisSymbolFrames, anim.MostElementsInAFrame);
            return null;
        }

        /// <summary>Removes bank <paramref name="name"/>; a kanim keeps at least one.</summary>
        public static string RemoveBank(KanimModel.Anim anim, string name)
        {
            int at = anim.Banks.FindIndex(b => b.Name == name);
            if (at < 0) return $"no bank {name}";
            if (anim.Banks.Count == 1) return "a kanim keeps at least one bank";
            int hash = anim.Banks[at].RootSymbol;
            anim.Banks.RemoveAt(at);
            if (!anim.Banks.Any(b => b.RootSymbol == hash) && !anim.Banks.SelectMany(b => b.Frames).SelectMany(f => f.Elements).Any(e => e.Symbol == hash))
                anim.Hashes.RemoveAll(h => h.Hash == hash);
            return null;
        }

        /// <summary>Inserts a frame at <paramref name="at"/> (0..count) of bank <paramref name="bank"/>: a
        /// copy of frame <paramref name="copyOf"/>, or empty when it is -1.</summary>
        public static string InsertFrame(KanimModel.Anim anim, string bank, int at, int copyOf = -1)
        {
            KanimModel.Bank b = anim.Banks.FirstOrDefault(x => x.Name == bank);
            if (b == null) return $"no bank {bank}";
            if (at < 0 || at > b.Frames.Count) return $"frame index {at} not in 0..{b.Frames.Count}";
            if (copyOf >= b.Frames.Count) return $"no frame {copyOf} to copy";
            b.Frames.Insert(at, copyOf >= 0 ? b.Frames[copyOf].Clone() : new KanimModel.Frame());
            return null;
        }

        /// <summary>Removes frame <paramref name="at"/> of bank <paramref name="bank"/>; a bank keeps one.</summary>
        public static string RemoveFrame(KanimModel.Anim anim, string bank, int at)
        {
            KanimModel.Bank b = anim.Banks.FirstOrDefault(x => x.Name == bank);
            if (b == null) return $"no bank {bank}";
            if (at < 0 || at >= b.Frames.Count) return $"no frame {at}";
            if (b.Frames.Count == 1) return "a bank keeps at least one frame";
            b.Frames.RemoveAt(at);
            return null;
        }

        // ------------------------------------------------------------ elements

        /// <summary>Inserts an element drawing frame <paramref name="symbolFrame"/> of symbol
        /// <paramref name="symbol"/> into frame <paramref name="frame"/> of bank <paramref name="bank"/>
        /// at draw position <paramref name="at"/> (-1 = on top, after the last), identity transform, full
        /// colour.</summary>
        public static string InsertElement(KanimModel.Build build, KanimModel.Anim anim, string bank, int frame, string symbol, int symbolFrame, int at = -1)
        {
            KanimModel.Bank b = anim.Banks.FirstOrDefault(x => x.Name == bank);
            if (b == null) return $"no bank {bank}";
            if (frame < 0 || frame >= b.Frames.Count) return $"no frame {frame}";
            KanimModel.Symbol s = Find(build, symbol);
            if (s == null) return $"no symbol {symbol}";
            if (!s.Frames.Any(f => f.SourceFrameNum <= symbolFrame && symbolFrame < f.SourceFrameNum + f.Duration))
                return $"symbol {symbol} has no frame {symbolFrame}";
            List<KanimModel.Element> els = b.Frames[frame].Elements;
            if (at < -1 || at > els.Count) return $"element index {at} not in 0..{els.Count}";
            els.Insert(at < 0 ? els.Count : at, new KanimModel.Element
            {
                Symbol = s.Hash, Frame = symbolFrame, Folder = s.Hash,
                A = 1, B = 1, G = 1, R = 1, M00 = 1, M11 = 1,
            });
            anim.MaxVisSymbolFrames = Math.Max(anim.MaxVisSymbolFrames, els.Count);
            Name(anim.Hashes, symbol);
            return null;
        }

        /// <summary>Removes element <paramref name="at"/> of frame <paramref name="frame"/> of bank
        /// <paramref name="bank"/>.</summary>
        public static string RemoveElement(KanimModel.Anim anim, string bank, int frame, int at)
        {
            KanimModel.Bank b = anim.Banks.FirstOrDefault(x => x.Name == bank);
            if (b == null) return $"no bank {bank}";
            if (frame < 0 || frame >= b.Frames.Count) return $"no frame {frame}";
            if (at < 0 || at >= b.Frames[frame].Elements.Count) return $"no element {at}";
            b.Frames[frame].Elements.RemoveAt(at);
            return null;
        }

        // ------------------------------------------------------------ bounds

        /// <summary>The bounds a frame record stores: the union of its elements' symbol-frame rectangles
        /// after each element's transform, as centre and size, y down (the parser negates y,
        /// KGlobalAnimParser). The game uses them only as abs-max sizes (unScaledSize,
        /// scaledBoundingRadius), so the true union is the safe value. Shipped exporters differ:
        /// kanimal stores x = w / 2 and a half-size square, WallPumps a negative height; loaded kanims keep
        /// theirs unless UpdateBounds is called. False when no element finds its symbol frame (an empty
        /// frame keeps 0, 0, 0, 0).</summary>
        public static bool FrameBounds(KanimModel.Build build, KanimModel.Frame frame, out float x, out float y, out float w, out float h)
        {
            x = y = w = h = 0;
            float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
            bool any = false;
            foreach (KanimModel.Element e in frame.Elements)
            {
                KanimModel.SymbolFrame sf = SymbolFrameOf(build, e.Symbol, e.Frame);
                if (sf == null) continue;
                for (int c = 0; c < 4; c++)
                {
                    float px = sf.X + ((c & 1) == 0 ? -0.5f : 0.5f) * sf.W;
                    float py = sf.Y + ((c & 2) == 0 ? -0.5f : 0.5f) * sf.H;
                    float tx = e.M00 * px + e.M01 * py + e.M02;
                    float ty = e.M10 * px + e.M11 * py + e.M12;
                    x0 = Math.Min(x0, tx); x1 = Math.Max(x1, tx);
                    y0 = Math.Min(y0, ty); y1 = Math.Max(y1, ty);
                    any = true;
                }
            }
            if (!any) return false;
            x = (x0 + x1) * 0.5f; y = -(y0 + y1) * 0.5f; w = x1 - x0; h = y1 - y0;
            return true;
        }

        /// <summary>Sets every frame's stored bounds from FrameBounds (call before a save).</summary>
        public static void UpdateBounds(KanimModel.Build build, KanimModel.Anim anim)
        {
            foreach (KanimModel.Frame f in anim.Banks.SelectMany(b => b.Frames))
            {
                if (FrameBounds(build, f, out float x, out float y, out float w, out float h)) { f.X = x; f.Y = y; f.W = w; f.H = h; }
                else { f.X = f.Y = f.W = f.H = 0; }
            }
        }

        // ------------------------------------------------------------ helpers

        public static KanimModel.Symbol Find(KanimModel.Build build, string name)
        {
            int hash = KanimModel.Hash(name);
            return build.Symbols.FirstOrDefault(s => s.Hash == hash);
        }

        /// <summary>The symbol frame an element's frame number lands in (PostParse's lookup:
        /// sourceFrameNum &lt;= n &lt; sourceFrameNum + duration), or null.</summary>
        public static KanimModel.SymbolFrame SymbolFrameOf(KanimModel.Build build, int symbol, int frameNum)
        {
            KanimModel.Symbol s = build.Symbols.FirstOrDefault(x => x.Hash == symbol);
            return s?.Frames.FirstOrDefault(f => f.SourceFrameNum <= frameNum && frameNum < f.SourceFrameNum + f.Duration);
        }

        /// <summary>Adds <paramref name="name"/> to a name table unless its hash is there.</summary>
        public static void Name(List<KanimModel.HashName> table, string name)
        {
            int hash = KanimModel.Hash(name);
            if (!table.Any(h => h.Hash == hash)) table.Add(new KanimModel.HashName(hash, name));
        }
    }
}
