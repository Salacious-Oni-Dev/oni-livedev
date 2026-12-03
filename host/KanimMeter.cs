using System;
using System.Collections.Generic;
using System.Linq;

namespace OniLiveDev
{
    /// <summary>The way a meter's level part fills: Up grows from the bottom edge, Down from the top, Left from the
    /// right edge, Right from the left edge.</summary>
    public enum KanimMeterDirection { Up, Down, Left, Right }

    /// <summary>What <see cref="KanimMeter.Generate"/> wrote, for logging.</summary>
    public sealed class KanimMeterResult
    {
        /// <summary>Non-meter banks that received a meter_target.</summary>
        public int BanksAnchored;
        /// <summary>meter_target elements added across all frames of those banks.</summary>
        public int AnchorElementsAdded;
        /// <summary>Frames of the "meter" bank (N).</summary>
        public int MeterFrames;
        /// <summary>meter_level elements written.</summary>
        public int LevelElements;
        /// <summary>meter_frame elements written; 0 when there is no frame part.</summary>
        public int FrameElements;
        /// <summary>True when a bank named "meter" existed and was replaced.</summary>
        public bool MeterReplaced;
    }

    /// <summary>
    /// Kanim Studio fill-meter generator, the vanilla meter contract: every bank but "meter" carries a
    /// "meter_target" anchor at the level part's pivot, and bank "meter" has N frames in which the "meter_level"
    /// element grows from 0 (frame 0 = 0%) to its full size (frame N-1 = 100%) along the direction axis, while an
    /// optional static "meter_frame" element sits behind it. Pure: it only edits the in-memory model.
    /// Idempotent: a second run replaces the anchors and the meter bank it wrote the first time.
    /// </summary>
    public static class KanimMeter
    {
        public const string TargetSymbol = "meter_target";
        public const string BankName = "meter";
        public const string FrameSymbol = "meter_frame";
        public const string LevelSymbol = "meter_level";

        public static KanimMeterResult Generate(KanimModel.Build build, KanimModel.Anim anim, string levelPart,
            string framePart = null, int frames = 100, KanimMeterDirection direction = KanimMeterDirection.Up)
        {
            if (build == null) throw new ArgumentNullException(nameof(build));
            if (anim == null) throw new ArgumentNullException(nameof(anim));
            if (string.IsNullOrEmpty(levelPart)) throw new ArgumentNullException(nameof(levelPart));
            if (frames < 2) throw new ArgumentOutOfRangeException(nameof(frames), frames, "a meter needs at least 2 frames");
            KanimModel.Symbol levelSrc = KanimCreate.Find(build, levelPart);
            if (levelSrc == null || levelSrc.Frames.Count == 0)
                throw new ArgumentException("level part " + levelPart + " is not a symbol of the model", nameof(levelPart));
            KanimModel.Symbol frameSrc = null;
            if (framePart != null)
            {
                frameSrc = KanimCreate.Find(build, framePart);
                if (frameSrc == null || frameSrc.Frames.Count == 0)
                    throw new ArgumentException("frame part " + framePart + " is not a symbol of the model", nameof(framePart));
            }

            var result = new KanimMeterResult();
            KanimModel.SymbolFrame lv = levelSrc.Frames[0];

            // The level part's pivot is minus the centre of its first symbol frame.
            // Edges of the level sprite in element space (x right, y down: the parser negates y, see KanimCreate.FrameBounds),
            // at identity. So yMax is the bottom edge on screen and yMin the top. With y read as up,
            // "Up" anchored yMin and the in-game bar filled from the top down (frame 50 drew the upper half).
            double xMin = lv.X - lv.W / 2.0, xMax = lv.X + lv.W / 2.0;
            double yMin = lv.Y - lv.H / 2.0, yMax = lv.Y + lv.H / 2.0;

            // (a) meter_target in every frame of every bank but "meter".
            KanimModel.Symbol target = EnsureTarget(build, anim);
            foreach (KanimModel.Bank bank in anim.Banks)
            {
                if (string.Equals(bank.Name, BankName, StringComparison.Ordinal)) continue;
                result.BanksAnchored++;
                foreach (KanimModel.Frame f in bank.Frames)
                {
                    f.Elements.RemoveAll(e => e.Symbol == target.Hash);
                    // Applying the level pivot here shifts child art that already carries its canvas position.
                    f.Elements.Add(NewElement(target, 0, 1, 1, 0, 0, 0, 0));
                    result.AnchorElementsAdded++;
                }
            }

            // (b) the meter bank.
            KanimModel.Symbol level = EnsurePart(build, anim, LevelSymbol, levelSrc);
            KanimModel.Symbol frame = frameSrc == null ? null : EnsurePart(build, anim, FrameSymbol, frameSrc);
            int levelFrameNum = level.Frames[0].SourceFrameNum;
            int frameFrameNum = frame == null ? 0 : frame.Frames[0].SourceFrameNum;

            int hash = KanimModel.Hash(BankName);
            int at = anim.Banks.FindIndex(b => string.Equals(b.Name, BankName, StringComparison.Ordinal));
            float rate = KanimCreate.Rate;
            if (at >= 0)
            {
                result.MeterReplaced = true;
                if (anim.Banks[at].Rate > 0) rate = anim.Banks[at].Rate;
            }
            var meter = new KanimModel.Bank { Name = BankName, RootSymbol = hash, Rate = rate };
            for (int i = 0; i < frames; i++)
            {
                double t = (double)i / (frames - 1);
                float s = (float)t;
                double keep = 1.0 - t;
                float sx = 1, sy = 1, tx = 0, ty = 0;
                switch (direction)
                {
                    case KanimMeterDirection.Up: sy = s; ty = (float)(yMax * keep); break;
                    case KanimMeterDirection.Down: sy = s; ty = (float)(yMin * keep); break;
                    case KanimMeterDirection.Left: sx = s; tx = (float)(xMax * keep); break;
                    default: sx = s; tx = (float)(xMin * keep); break;
                }
                var f = new KanimModel.Frame();
                if (frame != null)
                {
                    f.Elements.Add(NewElement(frame, frameFrameNum, 1, 1, 0, 0, 0, 0));
                    result.FrameElements++;
                }
                f.Elements.Add(NewElement(level, levelFrameNum, sx, sy, 0, 0, tx, ty));
                result.LevelElements++;
                if (KanimCreate.FrameBounds(build, f, out float bx, out float by, out float bw, out float bh))
                { f.X = bx; f.Y = by; f.W = bw; f.H = bh; }
                meter.Frames.Add(f);
            }
            if (at >= 0) anim.Banks[at] = meter; else anim.Banks.Add(meter);
            result.MeterFrames = frames;

            KanimCreate.Name(anim.Hashes, BankName);
            KanimCreate.Name(anim.Hashes, TargetSymbol);
            KanimCreate.Name(anim.Hashes, LevelSymbol);
            if (frame != null) KanimCreate.Name(anim.Hashes, FrameSymbol);
            anim.MaxVisSymbolFrames = Math.Max(anim.MaxVisSymbolFrames, anim.MostElementsInAFrame);
            // Let the writer derive the header counts from what the model now holds.
            anim.HeaderFrames = null;
            anim.HeaderElements = null;
            return result;
        }

        /// <summary>The symbol named <paramref name="name"/> holding clones of <paramref name="src"/>'s frames: created
        /// when absent, refreshed when it exists, the source itself when it already has that name.</summary>
        private static KanimModel.Symbol EnsurePart(KanimModel.Build build, KanimModel.Anim anim, string name, KanimModel.Symbol src)
        {
            int hash = KanimModel.Hash(name);
            if (src.Hash == hash) return src;
            KanimModel.Symbol sym = build.Symbols.FirstOrDefault(s => s.Hash == hash);
            if (sym == null)
            {
                sym = new KanimModel.Symbol { Hash = hash };
                build.Symbols.Add(sym);
            }
            sym.Path = build.Version > 9 ? hash : 0;
            sym.ColourChannel = src.ColourChannel;
            sym.Flags = src.Flags;
            sym.Frames = src.Frames.Select(f => f.Clone()).ToList();
            KanimCreate.Name(build.Hashes, name);
            KanimCreate.Name(anim.Hashes, name);
            return sym;
        }

        private static KanimModel.Symbol EnsureTarget(KanimModel.Build build, KanimModel.Anim anim)
        {
            KanimModel.Symbol sym = KanimCreate.Find(build, TargetSymbol);
            if (sym == null)
            {
                int hash = KanimModel.Hash(TargetSymbol);
                sym = new KanimModel.Symbol
                {
                    Hash = hash,
                    Path = build.Version > 9 ? hash : 0,
                    Frames = { new KanimModel.SymbolFrame { SourceFrameNum = 0, Duration = 1, ImageIdx = 0, W = 1, H = 1 } },
                };
                build.Symbols.Add(sym);
            }
            KanimCreate.Name(build.Hashes, TargetSymbol);
            KanimCreate.Name(anim.Hashes, TargetSymbol);
            return sym;
        }

        private static KanimModel.Element NewElement(KanimModel.Symbol sym, int symbolFrame, float m00, float m11,
            float m01, float m10, float m02, float m12)
        {
            return new KanimModel.Element
            {
                Symbol = sym.Hash, Frame = symbolFrame, Folder = sym.Hash,
                A = 1, B = 1, G = 1, R = 1,
                M00 = m00, M10 = m10, M01 = m01, M11 = m11, M02 = m02, M12 = m12,
            };
        }
    }
}
