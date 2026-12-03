using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace OniLiveDev
{
    /// <summary>
    /// Paints pixels of one symbol frame on a mod kanim's page texture, in place on the
    /// building. The target is the held frame's element: its symbol frame's rectangle on the page
    /// (KGlobalAnimParser.ParseBuildData turns the build's UVs into uvMin/uvMax, and its pivot into
    /// bboxMin/bboxMax). A world point maps to that rectangle through the inverse of the matrix the game
    /// draws the symbol with (KBatchedAnimController.GetSymbolTransform: the controller's
    /// GetTransformMatrix times the element's transform), then linearly from the bbox to the UVs.
    /// Every write is clipped to the rectangle, so neighbouring symbols on the page never change.
    /// The page is the live Texture2D the batch draws (KBatchGroupData.textures, the same objects as
    /// KAnimFile.mod.textures that KanimReloader reloads in place); it has a mip chain, so each stroke applies
    /// with updateMipmaps. Undo keeps per-stroke 16x16 tile deltas.
    /// </summary>
    public static class KanimPaint
    {
        private const int Tile = 16;

        public sealed class Target
        {
            public KBatchedAnimController Controller;
            public KAnim.Anim Anim; // the anim targeted; a reload generation swaps in a new one
            public int Element;
            public Texture2D Page;
            public int PageIndex;
            public RectInt Rect;
            public Vector2 BboxMin, BboxMax, UvMin, UvMax;
            public string Name, Folder;
            public Color32[] Work;
        }

        private sealed class Step
        {
            public readonly Dictionary<int, Color32[]> Before = new Dictionary<int, Color32[]>();
            public readonly Dictionary<int, Color32[]> After = new Dictionary<int, Color32[]>();
        }

        private static readonly List<Step> undo = new List<Step>();
        private static readonly List<Step> redo = new List<Step>();

        /// <summary>The undo step the page was last saved at (null: the state with no steps), so undoing or redoing back
        /// to it clears <see cref="Unsaved"/>; Push alone marks every page write unsaved (KanimPaint.Push).</summary>
        private static class SavedMark
        {
            internal static Step Top;

            internal static bool Off(List<Step> steps) => (steps.Count == 0 ? null : steps[steps.Count - 1]) != Top;
        }

        /// <summary>Undo steps that took a layer mask or a linework layer's lines off the layer (Delete / Apply Layer Mask,
        /// Rasterize Linework): undo puts that Data back, redo takes it off again (KanimPaint.Restored). Refused holds why
        /// Commit last turned a pixel edit away, for the screen's next result line (KanimPaint.TakeRefusal).</summary>
        private static class Drops
        {
            internal static readonly Dictionary<Step, object> Of = new Dictionary<Step, object>();
            internal static string Refused;
        }

        /// <summary>Makes <paramref name="step"/> (pixels or none) the newest undo step and ties <paramref name="data"/>,
        /// just removed from Mask.All or Linework.All, to it.</summary>
        private static void Dropped(Target t, Step step, object data)
        {
            if (!Record(t, step)) { undo.Add(step); redo.Clear(); }
            Drops.Of[step] = data;
        }

        /// <summary>A mask or linework Data that Create just added (the inverse of a drop: undo removes it, redo adds it).</summary>
        private sealed class Created
        {
            internal object Data;
        }

        private static void Restored(Step s, bool back)
        {
            if (!Drops.Of.TryGetValue(s, out object o)) return;
            if (o is Created c)
            {
                if (c.Data is Mask.Data cm) { Mask.All.Remove(cm); if (!back) Mask.All.Add(cm); Mask.Editing = !back; }
                else if (c.Data is Linework.Data cl) { Linework.All.Remove(cl); if (!back) Linework.All.Add(cl); }
                return;
            }
            if (o is Mask.Data m) { Mask.All.Remove(m); if (back) Mask.All.Add(m); Mask.Editing = false; }
            else if (o is Linework.Data l) { Linework.All.Remove(l); if (back) Linework.All.Add(l); }
        }

        /// <summary>Why the last pixel edit was turned away, once; null when none was.</summary>
        public static string TakeRefusal()
        {
            string r = Drops.Refused;
            Drops.Refused = null;
            return r;
        }

        /// <summary>SAI's layer Paint Effects: a paper Texture (Scale %, strength) and the Watercolor Fringe Effect (Width,
        /// strength). A kanim has no live per-layer effect, so like Mode they apply when the layer is merged down
        /// (Ops.Merge runs each upper texel through Apply; the studio's PaintEffects.ForMerge sets the Merge* fields).
        /// The papers are procedural stand-ins (SAI's own paper bitmaps are not ours to ship); the look of both effects
        /// is our approximation, not measured against SAI.</summary>
        public static class PaintFx
        {
            public static readonly string[] Textures = { "(none)", "Paper", "Canvas", "Rough", "Watercolor" };
            public static readonly string[] Effects = { "(none)", "Watercolor Fringe" };
            public static int MergeTexture, MergeEffect;
            public static float MergeScale = 100f, MergeTexStrength = 20f, MergeWidth = 1f, MergeEffStrength = 100f;

            private static float Hash(int x, int y)
            {
                unchecked
                {
                    uint h = (uint)x * 374761393u + (uint)y * 668265263u;
                    h = (h ^ (h >> 13)) * 1274126177u;
                    return ((h ^ (h >> 16)) & 0xFFFFFF) / 16777215f;
                }
            }

            private static float Noise(float x, float y)
            {
                int ix = Mathf.FloorToInt(x), iy = Mathf.FloorToInt(y);
                float fx = x - ix, fy = y - iy;
                fx = fx * fx * (3f - 2f * fx); fy = fy * fy * (3f - 2f * fy);
                float a = Mathf.Lerp(Hash(ix, iy), Hash(ix + 1, iy), fx);
                float b = Mathf.Lerp(Hash(ix, iy + 1), Hash(ix + 1, iy + 1), fx);
                return Mathf.Lerp(a, b, fy);
            }

            /// <summary>Paper height at texel (x, y), 0 = valley (paint thins).. 1 = peak, for paper <paramref name="kind"/>.</summary>
            public static float Paper(int kind, int x, int y, float scale)
            {
                float k = Mathf.Max(0.1f, scale / 100f), u = x / k, v = y / k;
                switch (kind)
                {
                    case 1: return Noise(u * 0.7f, v * 0.7f) * 0.6f + Hash(x, y) * 0.4f;
                    case 2: return 0.5f + 0.5f * Mathf.Sin(u * 1.6f) * Mathf.Sin(v * 1.6f);
                    case 3: return Noise(u / 5f, v / 5f) * 0.7f + Noise(u * 0.8f, v * 0.8f) * 0.3f;
                    case 4: return Noise(u / 12f, v / 12f) * 0.6f + Noise(u / 3f, v / 3f) * 0.4f;
                    default: return 1f;
                }
            }

            /// <summary>Texel (x, y) of <paramref name="t"/> with the Merge* texture and effect applied.</summary>
            public static Color32 Apply(Color32 s, Target t, int x, int y)
            {
                if (s.a == 0) return s;
                if (MergeTexture > 0 && MergeTexStrength > 0f)
                {
                    float p = Paper(MergeTexture, x, y, MergeScale);
                    s.a = (byte)Mathf.Clamp(Mathf.RoundToInt(s.a * (1f - MergeTexStrength / 100f * (1f - p))), 0, 255);
                }
                if (MergeEffect == 1 && MergeEffStrength > 0f && MergeWidth > 0f)
                {
                    // Watercolor Fringe: darken toward the paint's edge (the nearest clear texel within Width).
                    int r = Mathf.CeilToInt(MergeWidth), w = t.Page.width;
                    float best = float.MaxValue;
                    for (int dy = -r; dy <= r; dy++)
                        for (int dx = -r; dx <= r; dx++)
                        {
                            int qx = x + dx, qy = y + dy;
                            bool clear = !t.Rect.Contains(new Vector2Int(qx, qy)) || t.Work[qy * w + qx].a == 0;
                            if (clear) best = Mathf.Min(best, dx * dx + dy * dy);
                        }
                    float d = Mathf.Sqrt(best);
                    if (d <= MergeWidth + 0.5f)
                    {
                        float k = MergeEffStrength / 100f * (1f - (d - 1f) / Mathf.Max(1f, MergeWidth)) * 0.5f;
                        k = Mathf.Clamp01(k);
                        s.r = (byte)Mathf.RoundToInt(s.r * (1f - k));
                        s.g = (byte)Mathf.RoundToInt(s.g * (1f - k));
                        s.b = (byte)Mathf.RoundToInt(s.b * (1f - k));
                    }
                }
                return s;
            }
        }

        /// <summary>SAI's layer properties as the paint code applies them: Preserve Opacity for strokes on the current
        /// layer (alpha kept, empty texels untouched, the eraser does nothing), and the upper layer's blend Mode and
        /// Clipping Group for Merge Down (a kanim cannot blend or clip live, so they take effect when merged).</summary>
        public static class Fx
        {
            public static bool Preserve;
            public static int MergeMode;
            public static bool MergeClip;
            public static readonly string[] Modes = { "Normal", "Multiply", "Screen", "Overlay", "Luminosity", "Shade", "Lumi & Shade", "Binary Color" };

            /// <summary><paramref name="s"/> drawn on <paramref name="d"/> in blend <paramref name="mode"/> (index into
            /// Modes), clipped to <paramref name="d"/>'s alpha when <paramref name="clip"/>. Where the lower texel is
            /// clear the colour is the upper's own; the mixed colour fades in with the lower texel's alpha.</summary>
            public static Color32 Blend(Color32 s, Color32 d, int mode, bool clip)
            {
                if (clip) s.a = (byte)(s.a * d.a / 255);
                if (mode == 7) s.a = s.a >= 128 ? (byte)255 : (byte)0;
                if (s.a == 0) return d;
                if (mode <= 0 || mode >= 7 || d.a == 0) return Ops.Over(s, d);
                float da = d.a / 255f;
                byte Mix(byte sc, byte dc)
                {
                    float a = sc / 255f, b = dc / 255f;
                    float m = mode switch
                    {
                        1 => a * b,
                        2 => 1f - (1f - a) * (1f - b),
                        3 => b < 0.5f ? 2f * a * b : 1f - 2f * (1f - a) * (1f - b),
                        4 => Mathf.Min(1f, a + b),
                        5 => Mathf.Max(0f, a + b - 1f),
                        _ => Mathf.Clamp01(b + 2f * a - 1f),
                    };
                    return (byte)Mathf.Clamp(Mathf.RoundToInt(Mathf.Lerp(a, m, da) * 255f), 0, 255);
                }
                return Ops.Over(new Color32(Mix(s.r, d.r), Mix(s.g, d.g), Mix(s.b, d.b), s.a), d);
            }
        }

        public static Target Current { get; private set; }

        /// <summary>The page texels (x right, y up from the bottom row) a symbol frame's uv rect covers: Begin's target
        /// rect, and how kanim2 finds every symbol frame drawn from a painted rect (Kanim2Save.SavePackPaint).</summary>
        internal static RectInt RectOf(KAnim.Build.SymbolFrameInstance f, Texture2D page)
        {
            int x0 = Mathf.RoundToInt(Mathf.Min(f.uvMin.x, f.uvMax.x) * page.width);
            int x1 = Mathf.RoundToInt(Mathf.Max(f.uvMin.x, f.uvMax.x) * page.width);
            int y0 = Mathf.RoundToInt(Mathf.Min(f.uvMin.y, f.uvMax.y) * page.height);
            int y1 = Mathf.RoundToInt(Mathf.Max(f.uvMin.y, f.uvMax.y) * page.height);
            return new RectInt(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0));
        }
        public static int UndoCount => undo.Count;
        public static int RedoCount => redo.Count;

        /// <summary>Targets element <paramref name="element"/> of the held frame. Clears the undo history
        /// when the target's page changes. Null on success, else why.</summary>
        public static string Begin(KBatchedAnimController c, int element)
        {
            if (c == null || !KanimScrub.Holds(c))
                return "hold the anim first: painting applies to the held frame";
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
            if (data == null || !data.TryGetFrame(c.GetCurrentFrameIndex(), out KAnim.Anim.Frame frame) || element < 0 || element >= frame.numElements)
                return $"element {element} is not in the held frame";
            KAnim.Anim.FrameElement e = data.GetFrameElement(frame.firstElementIdx + element);
            KAnim.Build.Symbol sym = data.GetSymbol(e.symbol);
            int idx = sym?.frameLookup != null ? sym.GetFrameIdx(e.frame) : -1;
            if (idx < 0)
                return "the element's symbol frame is not in the build";
            KAnim.Build.SymbolFrameInstance f = data.GetSymbolFrameInstance(idx);
            if (f.buildImageIdx < 0 || f.buildImageIdx >= data.textures.Count)
                return "the symbol frame's page is not loaded";
            Texture2D page = data.textures[f.buildImageIdx];
            KAnimFile file = c.AnimFiles?.FirstOrDefault(a => a != null && a.GetData() == c.CurrentAnim.animFile);
            int pageIndex = file?.mod?.textures != null ? file.mod.textures.IndexOf(page) : -1;
            if (pageIndex < 0)
                return "not a mod kanim page: only a mod's own anim folder can be painted";
            if (!page.isReadable)
                return "the page texture is not CPU-readable";
            string name = KanimEdit.BaseName(file.name);
            // kanim2: a kanim2 file's folder (atlas: keep only); else the project working copy first (KanimStudio
            // project files), else the mod's folder.
            string kanim2Why = Kanim2Save.PaintRefusal(name);
            if (kanim2Why != null)
                return kanim2Why;
            string folder = Kanim2Save.FolderOf(name) ?? KanimStudio.Locate(name);
            if (folder == null)
                return "no project and no anim/*/" + name + "/ folder in any active mod";

            // kanim2: an atlas: pack page was built on the GPU; its CPU copy is read back once before it is read.
            Kanim2Save.SyncCpuIfPack(name, page);
            RectInt fr = RectOf(f, page);
            int x0 = fr.x, x1 = fr.xMax, y0 = fr.y, y1 = fr.yMax;
            // The history stays across a reload generation of the same page (a fresh reload after a save
            // makes new texture objects) only while its pixels are the working copy's: tile deltas taken on
            // other pixels would undo someone else's edit.
            // The same page object as the current target: its working copy already mirrors the page (every write goes
            // Work -> Push; Preview shows over it and puts it back), so reuse it. Reading the whole page (GetPixels32,
            // 2 MB for 1024x512) on every Begin froze the first brush click about 1 s: Brush.Target with no layer
            // selected Begins each element of the frame in turn (45 on algae_distillery, ~20 ms each).
            bool samePage = Current != null && Current.Page == page;
            Color32[] work = samePage ? Current.Work : page.GetPixels32();
            var rect = fr;
            if (Current == null || Current.Name != name || Current.PageIndex != pageIndex || !Current.Rect.Equals(rect))
            {
                Selection = null;
                Ops.Inverted = false;
            }
            bool fresh = false;
            if (Current == null || (Current.Page != page && (Current.Name != name || Current.PageIndex != pageIndex || !SamePixels(Current.Work, work))))
            {
                undo.Clear();
                redo.Clear();
                Drops.Of.Clear();
                // The loaded page is the saved state now: a mark left on a cleared step never matches again, so undoing
                // back to these pixels would never clear Unsaved (SavedMark.Off).
                SavedMark.Top = null;
                fresh = true;
            }
            Current = new Target
            {
                Controller = c, Anim = c.CurrentAnim, Element = element, Page = page, PageIndex = pageIndex,
                Rect = rect,
                BboxMin = f.bboxMin, BboxMax = f.bboxMax, UvMin = f.uvMin, UvMax = f.uvMax,
                Name = name, Folder = folder, Work = work,
            };
            Mask.Sync(Current, fresh);
            Linework.Sync(Current, fresh);
            // One line per page change, not per element: the scan above would write 45 log lines (Debug.Log + file) per click.
            if (!samePage) LiveLog.Write($"LIVEDEV-KANIM-PAINT target name={name} element={element} symbol={e.symbol.HashValue} page={pageIndex} {page.width}x{page.height} mips={page.mipmapCount} rect=({x0},{y0},{x1 - x0},{y1 - y0}) fresh={fresh} masks={Mask.All.Count}");
            return null;
        }

        /// <summary>File > Close project without saving: the
        /// strokes since the last save are dropped (the page reloads from its folder) and the paint target, history and
        /// selection are let go, so the next project starts clean. Returns the reload's error, else null.</summary>
        public static string Forget()
        {
            Target t = Current;
            string reloaded = null;
            if (Unsaved && t != null && t.Controller != null && t.Folder != null)
                reloaded = KanimEdit.ReloadFromFolder(t.Controller, t.Name, t.Folder, KanimScrub.Frame);
            undo.Clear();
            redo.Clear();
            Drops.Of.Clear();
            SavedMark.Top = null;
            ClearSelection();
            Current = null;
            Unsaved = false;
            return reloaded;
        }

        public static bool SamePixels(Color32[] a, Color32[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i].r != b[i].r || a[i].g != b[i].g || a[i].b != b[i].b || a[i].a != b[i].a) return false;
            return true;
        }

        /// <summary>The matrix the game draws the target's symbol with: symbol-frame (bbox) space to world.</summary>
        private static bool SymbolToWorld(Target t, out Matrix2x3 m)
        {
            m = default;
            if (t?.Controller == null || !KanimEdit.TryGetElement(t.Controller, t.Element, out Matrix2x3 element))
                return false;
            m = t.Controller.GetTransformMatrix() * element;
            return true;
        }

        /// <summary>The page texel (x right, y up from the page's bottom row, as GetPixels32 indexes it)
        /// under world point <paramref name="world"/>, as fractional coordinates. False if the symbol
        /// is not shown or its matrix is singular.</summary>
        public static bool WorldToTexel(Vector2 world, out Vector2 texel)
        {
            texel = default;
            Target t = Current;
            if (!SymbolToWorld(t, out Matrix2x3 m))
                return false;
            float det = m.m00 * m.m11 - m.m01 * m.m10;
            if (Math.Abs(det) < 1e-12f)
                return false;
            float wx = world.x - m.m02, wy = world.y - m.m12;
            float lx = (m.m11 * wx - m.m01 * wy) / det;
            float ly = (-m.m10 * wx + m.m00 * wy) / det;
            float u = t.UvMin.x + (lx - t.BboxMin.x) / (t.BboxMax.x - t.BboxMin.x) * (t.UvMax.x - t.UvMin.x);
            float v = t.UvMin.y + (ly - t.BboxMin.y) / (t.BboxMax.y - t.BboxMin.y) * (t.UvMax.y - t.UvMin.y);
            texel = new Vector2(u * t.Page.width, v * t.Page.height);
            return true;
        }

        /// <summary>The world point over the centre of page texel (<paramref name="x"/>, <paramref name="y"/>):
        /// the forward map, for the cursor and the in-game check.</summary>
        public static bool TexelToWorld(int x, int y, out Vector2 world)
        {
            world = default;
            Target t = Current;
            // A reload destroys the page texture under a live target (Unity-null); the studio guide asks every
            // frame, so answer "no position" until the next Begin re-targets instead of throwing each frame.
            if (t == null || t.Page == null || !SymbolToWorld(t, out Matrix2x3 m))
                return false;
            float u = (x + 0.5f) / t.Page.width, v = (y + 0.5f) / t.Page.height;
            float lx = t.BboxMin.x + (u - t.UvMin.x) / (t.UvMax.x - t.UvMin.x) * (t.BboxMax.x - t.BboxMin.x);
            float ly = t.BboxMin.y + (v - t.UvMin.y) / (t.UvMax.y - t.UvMin.y) * (t.BboxMax.y - t.BboxMin.y);
            Vector3 w = m * new Vector3(lx, ly, 0f);
            world = new Vector2(w.x, w.y);
            return true;
        }

        /// <summary>Rectangle select: the page texels the brush, eraser and fill may write, always inside the
        /// target rectangle. Null means the whole rectangle. Kept across a re-target of the same rectangle.</summary>
        public static RectInt? Selection { get; private set; }

        /// <summary>Selects the texels spanned by the two world corners (in either order), clipped to the target
        /// rectangle. False, and the selection unchanged, if the span misses the rectangle.</summary>
        public static bool Select(Vector2 fromWorld, Vector2 toWorld)
        {
            Target t = Current;
            if (t == null || !WorldToTexel(fromWorld, out Vector2 a) || !WorldToTexel(toWorld, out Vector2 b))
                return false;
            int x0 = Math.Max(Mathf.FloorToInt(Mathf.Min(a.x, b.x)), t.Rect.x), x1 = Math.Min(Mathf.FloorToInt(Mathf.Max(a.x, b.x)), t.Rect.xMax - 1);
            int y0 = Math.Max(Mathf.FloorToInt(Mathf.Min(a.y, b.y)), t.Rect.y), y1 = Math.Min(Mathf.FloorToInt(Mathf.Max(a.y, b.y)), t.Rect.yMax - 1);
            if (x0 > x1 || y0 > y1)
                return false;
            Selection = new RectInt(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
            Ops.Inverted = false;
            SelMask.Drop();
            return true;
        }

        public static void ClearSelection() { Selection = null; Ops.Inverted = false; SelMask.Drop(); }

        /// <summary>Selects the whole target rectangle (SAI Select All, Ctrl+A). False with no target.</summary>
        public static bool SelectAll()
        {
            if (Current == null) return false;
            Selection = Current.Rect;
            Ops.Inverted = false;
            SelMask.Drop();
            return true;
        }

        /// <summary>Whether a write may land on texel (<paramref name="x"/>, <paramref name="y"/>): inside the target
        /// rectangle and the selection.</summary>
        private static bool Editable(Target t, int x, int y)
        {
            var p = new Vector2Int(x, y);
            return t.Rect.Contains(p) && (Selection == null || (Selection.Value.Contains(p) && SelMask.In(x, y)) != Ops.Inverted);
        }

        /// <summary>
        /// a selection of any shape. <see cref="Selection"/>
        /// stays the shape's bounding rectangle (so Copy, Paste, Transform and Crop keep working on it) and
        /// <see cref="Bits"/> says which texels of that rectangle are in. The mask counts only while
        /// <see cref="Selection"/> still equals <see cref="Box"/>: any rectangle select, Select All, Paste or crop that
        /// moves the selection leaves it behind. Editable reads it, so the brush, eraser, bucket, Cut and Invert
        /// Selection all follow the shape. A separate nested class so the EnC watcher can add it to the running game.
        /// </summary>
        public static class SelMask
        {
            public static bool[] Bits;
            public static RectInt Box;
            /// <summary>Bumped on every change, so the outline view knows when to redraw.</summary>
            public static int Version;

            public static bool On => Bits != null && Selection is RectInt s && s.Equals(Box);

            /// <summary>Whether page texel (x, y) is in the shape (true for a plain rectangle selection).</summary>
            public static bool In(int x, int y)
            {
                if (!On) return true;
                int i = x - Box.x, j = y - Box.y;
                return i >= 0 && j >= 0 && i < Box.width && j < Box.height && Bits[j * Box.width + i];
            }

            public static void Drop() { Bits = null; Version++; }

            /// <summary>The current selection as one bit per texel of the target rectangle (inversion applied).</summary>
            public static bool[] Full(Target t)
            {
                RectInt r = t.Rect;
                var bits = new bool[r.width * r.height];
                if (Selection == null) return bits;
                for (int y = r.y; y < r.yMax; y++)
                    for (int x = r.x; x < r.xMax; x++)
                        bits[(y - r.y) * r.width + x - r.x] = (Selection.Value.Contains(new Vector2Int(x, y)) && In(x, y)) != Ops.Inverted;
                return bits;
            }

            /// <summary>Makes <paramref name="bits"/> (one per texel of <paramref name="area"/>) the selection: trimmed to
            /// its bounding rectangle, a plain rectangle when every texel of it is in, cleared when none is. Returns the
            /// texels selected.</summary>
            public static int Set(bool[] bits, RectInt area)
            {
                int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue, n = 0;
                for (int j = 0; j < area.height; j++)
                    for (int i = 0; i < area.width; i++)
                        if (bits[j * area.width + i])
                        {
                            n++;
                            if (i < x0) x0 = i; if (i > x1) x1 = i;
                            if (j < y0) y0 = j; if (j > y1) y1 = j;
                        }
                Ops.Inverted = false;
                Version++;
                if (n == 0) { Selection = null; Bits = null; return 0; }
                var box = new RectInt(area.x + x0, area.y + y0, x1 - x0 + 1, y1 - y0 + 1);
                Selection = box;
                if (n == box.width * box.height) { Bits = null; return n; }
                var b = new bool[box.width * box.height];
                for (int j = 0; j < box.height; j++)
                    for (int i = 0; i < box.width; i++)
                        b[j * box.width + i] = bits[(y0 + j) * area.width + x0 + i];
                Box = box;
                Bits = b;
                return n;
            }

            /// <summary>Lasso: the closed polygon through the world points (even-odd, texel centres), clipped to the target
            /// rectangle, replaces the selection. Returns the texels selected, -1 with no target or under 3 points.</summary>
            public static int Lasso(List<Vector2> world)
            {
                Target t = Current;
                if (t == null || world == null || world.Count < 3) return -1;
                var pts = new List<Vector2>(world.Count);
                foreach (Vector2 w in world)
                    if (WorldToTexel(w, out Vector2 p)) pts.Add(p);
                if (pts.Count < 3) return -1;
                RectInt r = t.Rect;
                var bits = new bool[r.width * r.height];
                var xs = new List<float>();
                for (int y = r.y; y < r.yMax; y++)
                {
                    float cy = y + 0.5f;
                    xs.Clear();
                    for (int k = 0; k < pts.Count; k++)
                    {
                        Vector2 a = pts[k], b = pts[(k + 1) % pts.Count];
                        if ((a.y <= cy) == (b.y <= cy)) continue;
                        xs.Add(a.x + (cy - a.y) / (b.y - a.y) * (b.x - a.x));
                    }
                    xs.Sort();
                    for (int k = 0; k + 1 < xs.Count; k += 2)
                    {
                        int xa = Math.Max(r.x, Mathf.CeilToInt(xs[k] - 0.5f)), xb = Math.Min(r.xMax - 1, Mathf.FloorToInt(xs[k + 1] - 0.5f));
                        for (int x = xa; x <= xb; x++) bits[(y - r.y) * r.width + x - r.x] = true;
                    }
                }
                return Set(bits, r);
            }

            /// <summary>Magic Wand: the texels matching the clicked one within <paramref name="tolerance"/> per channel
            /// (connected to it when <paramref name="contiguous"/>, as the bucket's fill) replace the selection. Returns
            /// the texels selected, -1 off the target.</summary>
            public static int Wand(Vector2 world, int tolerance, bool contiguous)
            {
                Target t = Current;
                if (t == null || !WorldToTexel(world, out Vector2 p)) return -1;
                int sx = Mathf.FloorToInt(p.x), sy = Mathf.FloorToInt(p.y);
                RectInt r = t.Rect;
                if (!r.Contains(new Vector2Int(sx, sy))) return -1;
                int w = t.Page.width;
                Color32 seed = t.Work[sy * w + sx];
                bool Match(int x, int y)
                {
                    Color32 c = t.Work[y * w + x];
                    return Math.Abs(c.r - seed.r) <= tolerance && Math.Abs(c.g - seed.g) <= tolerance &&
                           Math.Abs(c.b - seed.b) <= tolerance && Math.Abs(c.a - seed.a) <= tolerance;
                }
                var bits = new bool[r.width * r.height];
                if (contiguous)
                {
                    var todo = new Stack<Vector2Int>();
                    todo.Push(new Vector2Int(sx, sy));
                    bits[(sy - r.y) * r.width + sx - r.x] = true;
                    while (todo.Count > 0)
                    {
                        Vector2Int q = todo.Pop();
                        for (int d = 0; d < 4; d++)
                        {
                            int nx = q.x + (d == 0 ? 1 : d == 1 ? -1 : 0), ny = q.y + (d == 2 ? 1 : d == 3 ? -1 : 0);
                            if (nx < r.x || ny < r.y || nx >= r.xMax || ny >= r.yMax) continue;
                            int k = (ny - r.y) * r.width + nx - r.x;
                            if (bits[k] || !Match(nx, ny)) continue;
                            bits[k] = true;
                            todo.Push(new Vector2Int(nx, ny));
                        }
                    }
                }
                else
                    for (int y = r.y; y < r.yMax; y++)
                        for (int x = r.x; x < r.xMax; x++)
                            bits[(y - r.y) * r.width + x - r.x] = Match(x, y);
                return Set(bits, r);
            }

            /// <summary>SelPen / SelEras: round dabs of <paramref name="size"/> texels from one world point to the next,
            /// added to (or, with <paramref name="erase"/>, taken from) the selection. Returns the texels now selected,
            /// -1 off the target.</summary>
            public static int Pen(Vector2 fromWorld, Vector2 toWorld, float size, bool erase)
            {
                Target t = Current;
                if (t == null || !WorldToTexel(fromWorld, out Vector2 a) || !WorldToTexel(toWorld, out Vector2 b)) return -1;
                RectInt r = t.Rect;
                bool[] bits = Full(t);
                float rad = Mathf.Max(0.5f, size / 2f);
                int steps = Mathf.Max(1, Mathf.CeilToInt((b - a).magnitude / Mathf.Max(0.5f, rad / 2f)));
                for (int k = 0; k <= steps; k++)
                {
                    Vector2 c = Vector2.Lerp(a, b, k / (float)steps);
                    int x0 = Math.Max(r.x, Mathf.FloorToInt(c.x - rad)), x1 = Math.Min(r.xMax - 1, Mathf.CeilToInt(c.x + rad));
                    int y0 = Math.Max(r.y, Mathf.FloorToInt(c.y - rad)), y1 = Math.Min(r.yMax - 1, Mathf.CeilToInt(c.y + rad));
                    for (int y = y0; y <= y1; y++)
                        for (int x = x0; x <= x1; x++)
                        {
                            float dx = x + 0.5f - c.x, dy = y + 0.5f - c.y;
                            if (dx * dx + dy * dy <= rad * rad) bits[(y - r.y) * r.width + x - r.x] = !erase;
                        }
                }
                return Set(bits, r);
            }
        }

        /// <summary>One stroke from <paramref name="fromWorld"/> to <paramref name="toWorld"/>: square or round
        /// anti-aliased dabs of <paramref name="size"/> texels (0.5 to 500, SAI's range) along the line, clipped to the target
        /// rectangle and the selection, in <paramref name="colour"/> (alpha 0 erases). One undo step; with <paramref name="append"/>
        /// it joins the last step (the next mouse sample of the same drag). Returns the texels written.</summary>
        public static int Stroke(Vector2 fromWorld, Vector2 toWorld, Color32 colour, float size, bool round, bool append = false)
        {
            Target t = Current;
            if (t == null || !WorldToTexel(fromWorld, out Vector2 a) || !WorldToTexel(toWorld, out Vector2 b))
                return 0;
            size = Mathf.Clamp(size, 0.5f, Ink.MaxSize);
            Linework.Data lw = Linework.Of(t);
            if (lw != null) return Linework.Stroke(t, lw, a, b, colour, Mathf.Clamp(Mathf.RoundToInt(size), 1, Ink.MaxSize), round, append);
            Step step = new Step();
            if (append && undo.Count > 0 && redo.Count == 0)
            {
                step = undo[undo.Count - 1];
                undo.RemoveAt(undo.Count - 1);
            }
            int written = Ink.Segment(t, step, a, b, colour, size, round, append);
            return Commit(t, step) ? written : 0;
        }

        /// <summary>The raster tip the next strokes use (the studio sets it from the tool, as SAI's per-tool settings):
        /// Edge 0 (softest, SAI's left edge button) to 3 (hardest), Density 0..1. Linework keeps its own hard disc.</summary>
        public static class Tip
        {
            public static int Edge = 3;
            public static float Density = 1f;
            /// <summary>SAI's brush shape list (its brushform.conf): 0 (simple circle), 1 Spread, 2 Spread&amp;Noise (blot
            /// maps: a ragged, eroded edge), 3 Bristle, 4 Flat Bristle (element maps: streaks along the stroke). Our maps
            /// are procedural stand-ins, SAI's bitmaps are not ours to ship. ShapeVal is the strength 0..1.</summary>
            public static int Shape;
            public static float ShapeVal = 0.5f;
            /// <summary>SAI's brush texture list (its brushtex.conf): 0 (no texture), 1 Paper, 2 Canvas, the same grain as
            /// PaintFx.Paper fixed to the canvas texels; TexVal is the strength 0..1.</summary>
            public static int Texture;
            public static float TexVal = 0.95f;
            /// <summary>The square tip's turn in texel space, radians (0: on the layer's pixel grid). The studio's
            /// upright-square toggle sets it so the square stands upright on screen over a turned layer.</summary>
            public static float SquareTurn;
        }

        /// <summary>The brush engine: SAI-style anti-aliased dabs at
        /// fractional texel centres, spaced along the stroke (not Bresenham on floored texels), each texel taking the
        /// highest coverage any dab of the stroke gave it over the texel it had before the stroke (so overlapping dabs
        /// and repeated mouse samples never build up or leave spikes). Round: coverage = radius + 0.5 - distance, one
        /// texel of edge; Square: the same per axis.</summary>
        private static class Ink
        {
            internal const int MaxSize = 500;
            private static Step stroke;
            private static readonly Dictionary<int, float> cov = new Dictionary<int, float>();
            private static float carry;
            /// <summary>The stroke's direction (the bristle shapes streak along it).</summary>
            private static Vector2 dir = Vector2.right;

            private static float Hash(int x, int y)
            {
                unchecked
                {
                    uint h = (uint)x * 374761393u + (uint)y * 668265263u;
                    h = (h ^ (h >> 13)) * 1274126177u;
                    return ((h ^ (h >> 16)) & 0xFFFFFF) / 16777215f;
                }
            }

            private static float Noise(float x, float y)
            {
                int ix = Mathf.FloorToInt(x), iy = Mathf.FloorToInt(y);
                float fx = x - ix, fy = y - iy;
                fx = fx * fx * (3f - 2f * fx); fy = fy * fy * (3f - 2f * fy);
                return Mathf.Lerp(Mathf.Lerp(Hash(ix, iy), Hash(ix + 1, iy), fx), Mathf.Lerp(Hash(ix, iy + 1), Hash(ix + 1, iy + 1), fx), fy);
            }

            /// <summary>The brush shape and texture factor 0..1 at texel (x, y) of a dab centred (dx, dy) away, radius
            /// <paramref name="rad"/> (Tip.Shape, Tip.Texture). Our approximation of SAI's maps, not measured against SAI.</summary>
            internal static float Form(int x, int y, float dx, float dy, float rad)
            {
                float f = 1f, sv = Mathf.Clamp01(Tip.ShapeVal);
                float r = Mathf.Sqrt(dx * dx + dy * dy) / Mathf.Max(0.5f, rad);
                switch (Tip.Shape)
                {
                    case 1:
                    case 2:
                        // Blot: the edge eaten by a grain fixed to the canvas, deeper toward the rim.
                        float g = Noise(x * 0.45f, y * 0.45f) * 0.7f + Hash(x, y) * 0.3f;
                        f = 1f - sv * Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.3f, 1f, r)) * Mathf.Clamp01(g * 1.6f);
                        if (Tip.Shape == 2) f *= 1f - sv * 0.6f * Hash(x * 7 + 3, y * 13 + 1);
                        break;
                    case 3:
                    case 4:
                        // Bristle: hairs across the stroke, each its own strength, so the dabs leave streaks along it.
                        Vector2 n = new Vector2(-dir.y, dir.x);
                        float across = (dx * n.x + dy * n.y) / Mathf.Max(0.5f, rad), along = (dx * dir.x + dy * dir.y) / Mathf.Max(0.5f, rad);
                        float hairs = Mathf.Max(4f, rad * (Tip.Shape == 4 ? 1.2f : 0.8f));
                        int hair = Mathf.FloorToInt((across + 1f) * 0.5f * hairs);
                        float h = Hash(hair, 7919);
                        f = 1f - sv * (h < 0.35f ? 0.95f : (1f - h) * 0.8f);
                        // Flat Bristle: a flat brush, wide across the stroke and thin along it.
                        if (Tip.Shape == 4) f *= Mathf.Clamp01((0.35f - Mathf.Abs(along)) * Mathf.Max(0.5f, rad) + 0.5f);
                        break;
                }
                if (Tip.Texture > 0) f *= 1f - Mathf.Clamp01(Tip.TexVal) * (1f - PaintFx.Paper(Tip.Texture, x, y, 100f));
                return f;
            }

            internal static int Segment(Target t, Step step, Vector2 a, Vector2 b, Color32 colour, float size, bool round, bool append)
            {
                if (!append || stroke != step) { stroke = step; cov.Clear(); carry = 0f; }
                if ((b - a).sqrMagnitude > 1e-6f) dir = (b - a).normalized;
                float spacing = Mathf.Max(0.25f, size * 0.1f);
                float len = Vector2.Distance(a, b);
                int n = 0;
                if (len < 1e-4f) { if (!append || cov.Count == 0) n += Dab(t, step, a, colour, size, round); return n; }
                for (float d = append ? carry : 0f; d <= len; d += spacing)
                {
                    n += Dab(t, step, Vector2.Lerp(a, b, d / len), colour, size, round);
                    carry = d + spacing - len;
                }
                return n;
            }

            internal static float Coverage(float dx, float dy, float rad, bool round)
            {
                if (round) return Mathf.Clamp01(rad + 0.5f - Mathf.Sqrt(dx * dx + dy * dy));
                return Mathf.Clamp01(rad + 0.5f - Math.Abs(dx)) * Mathf.Clamp01(rad + 0.5f - Math.Abs(dy));
            }

            /// <summary>SAI's raster dab:
            /// edge 0 (softest) is a Gaussian of sigma 0.45 r; edges 1-3 are a flat core with a linear ramp of width w
            /// centred on R (1: R 0.85 r, w max(2, 0.33 r); 2: R 0.9 r, w max(1.2, 0.18 r); 3: R 0.85 r, w 1.2), so a
            /// hard size-20 dab is ~17 texels across as in SAI, not 20. Square applies the same ramp per axis. The
            /// coverage is capped by Tip.Density as SAI's Density: 1 - (1 - d)^2 (density 50 measured 0.70 alpha).</summary>
            internal static float Profile(float dx, float dy, float rad, bool round)
            {
                int e = Mathf.Clamp(Tip.Edge, 0, 3);
                float k;
                if (e == 0)
                {
                    float s = Mathf.Max(0.5f, 0.45f * rad);
                    if (!round && Tip.SquareTurn != 0f) Turn(ref dx, ref dy);
                    k = round ? Mathf.Exp(-(dx * dx + dy * dy) / (2f * s * s)) : Mathf.Exp(-(dx * dx) / (2f * s * s)) * Mathf.Exp(-(dy * dy) / (2f * s * s));
                }
                else
                {
                    float R = e == 2 ? 0.9f * rad : 0.85f * rad;
                    float w = e == 1 ? Mathf.Max(2f, 0.33f * rad) : e == 2 ? Mathf.Max(1.2f, 0.18f * rad) : 1.2f;
                    float Ramp(float d) => Mathf.Clamp01((R - d) / w + 0.5f);
                    if (!round && Tip.SquareTurn != 0f) Turn(ref dx, ref dy);
                    k = round ? Ramp(Mathf.Sqrt(dx * dx + dy * dy)) : Ramp(Math.Abs(dx)) * Ramp(Math.Abs(dy));
                }
                float dn = Mathf.Clamp01(Tip.Density);
                return k * (1f - (1f - dn) * (1f - dn));
            }

            /// <summary>(dx, dy) in the turned square's own axes (Tip.SquareTurn).</summary>
            private static void Turn(ref float dx, ref float dy)
            {
                float c = Mathf.Cos(Tip.SquareTurn), s = Mathf.Sin(Tip.SquareTurn);
                float u = dx * c + dy * s, v = -dx * s + dy * c;
                dx = u; dy = v;
            }

            /// <summary>How far from the centre a dab of the current edge can reach (the Gaussian runs past r; a turned
            /// square reaches its corners, r times the square root of 2).</summary>
            internal static float Reach(float rad) => (Tip.Edge <= 0 ? Mathf.Max(0.5f, 0.45f * rad) * 3.2f : rad + 1f) * (Tip.SquareTurn != 0f ? 1.42f : 1f);

            private static int Dab(Target t, Step step, Vector2 c, Color32 colour, float size, bool round)
            {
                float rad = size / 2f, reach = Reach(rad);
                int x0 = Mathf.FloorToInt(c.x - reach), x1 = Mathf.CeilToInt(c.x + reach);
                int y0 = Mathf.FloorToInt(c.y - reach), y1 = Mathf.CeilToInt(c.y + reach);
                int w = t.Page.width, n = 0;
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        float k = Profile(x + 0.5f - c.x, y + 0.5f - c.y, rad, round);
                        if (k > 0.002f && (Tip.Shape != 0 || Tip.Texture != 0)) k *= Form(x, y, x + 0.5f - c.x, y + 0.5f - c.y, rad);
                        if (k <= 0.002f || !Editable(t, x, y)) continue;
                        int i = y * w + x;
                        cov.TryGetValue(i, out float had);
                        if (k <= had) continue;
                        cov[i] = k;
                        Color32 o = Original(t, step, x, y);
                        Color32 put = Blend(o, colour, k);
                        Color32 now = t.Work[i];
                        if (now.r == put.r && now.g == put.g && now.b == put.b && now.a == put.a) continue;
                        Set(t, step, x, y, put);
                        n++;
                    }
                return n;
            }

            /// <summary>The texel as it was before this stroke: from the step's saved tile if the stroke already touched it.</summary>
            private static Color32 Original(Target t, Step step, int x, int y)
            {
                int across = (t.Page.width + Tile - 1) / Tile;
                int key = (y / Tile) * across + x / Tile;
                if (!step.Before.TryGetValue(key, out Color32[] tile)) return t.Work[y * t.Page.width + x];
                RectInt r = TileRect(t, key);
                return tile[(y - r.y) * r.width + (x - r.x)];
            }

            /// <summary>Paint <paramref name="c"/> over <paramref name="o"/> at coverage <paramref name="k"/>: source-over,
            /// alpha 0 erases (alpha scaled by 1 - k), Preserve Opacity keeps <paramref name="o"/>'s alpha.</summary>
            internal static Color32 Blend(Color32 o, Color32 c, float k)
            {
                if (c.a == 0) return new Color32(o.r, o.g, o.b, (byte)Mathf.RoundToInt(o.a * (1f - k)));
                float sa = k * c.a / 255f, da = o.a / 255f;
                if (Fx.Preserve)
                {
                    if (o.a == 0) return o;
                    return new Color32((byte)Mathf.RoundToInt(Mathf.Lerp(o.r, c.r, sa)), (byte)Mathf.RoundToInt(Mathf.Lerp(o.g, c.g, sa)), (byte)Mathf.RoundToInt(Mathf.Lerp(o.b, c.b, sa)), o.a);
                }
                float a = sa + da * (1f - sa);
                if (a <= 0f) return new Color32(0, 0, 0, 0);
                byte Ch(byte s, byte d) => (byte)Mathf.Clamp(Mathf.RoundToInt((s * sa + d * da * (1f - sa)) / a), 0, 255);
                return new Color32(Ch(c.r, o.r), Ch(c.g, o.g), Ch(c.b, o.b), (byte)Mathf.Clamp(Mathf.RoundToInt(a * 255f), 0, 255));
            }
        }

        /// <summary>Fills from the texel under <paramref name="world"/> with <paramref name="colour"/>, inside the target
        /// rectangle and the selection (a seed outside them fills nothing): the 4-connected region (<paramref name="contiguous"/>) or every texel of the rectangle whose
        /// channels are each within <paramref name="tolerance"/> (0 to 255) of the seed texel's. One undo step.
        /// Returns the texels written.</summary>
        public static int Fill(Vector2 world, Color32 colour, int tolerance, bool contiguous)
        {
            Target t = Current;
            if (t == null || !WorldToTexel(world, out Vector2 p))
                return 0;
            int sx = Mathf.FloorToInt(p.x), sy = Mathf.FloorToInt(p.y);
            RectInt r = t.Rect;
            if (!Editable(t, sx, sy))
                return 0;
            int w = t.Page.width;
            Color32 seed = t.Work[sy * w + sx];
            bool Match(int x, int y)
            {
                Color32 c = t.Work[y * w + x];
                return Math.Abs(c.r - seed.r) <= tolerance && Math.Abs(c.g - seed.g) <= tolerance &&
                       Math.Abs(c.b - seed.b) <= tolerance && Math.Abs(c.a - seed.a) <= tolerance;
            }
            var step = new Step();
            var seen = new bool[r.width * r.height];
            int written = 0;
            if (contiguous)
            {
                var todo = new Stack<Vector2Int>();
                todo.Push(new Vector2Int(sx, sy));
                seen[(sy - r.y) * r.width + sx - r.x] = true;
                while (todo.Count > 0)
                {
                    Vector2Int q = todo.Pop();
                    Set(t, step, q.x, q.y, colour);
                    written++;
                    foreach (Vector2Int n in new[] { new Vector2Int(q.x + 1, q.y), new Vector2Int(q.x - 1, q.y), new Vector2Int(q.x, q.y + 1), new Vector2Int(q.x, q.y - 1) })
                    {
                        if (!Editable(t, n.x, n.y) || seen[(n.y - r.y) * r.width + n.x - r.x] || !Match(n.x, n.y))
                            continue;
                        seen[(n.y - r.y) * r.width + n.x - r.x] = true;
                        todo.Push(n);
                    }
                }
            }
            else
            {
                for (int y = r.y; y < r.yMax; y++)
                    for (int x = r.x; x < r.xMax; x++)
                        if (Editable(t, x, y) && Match(x, y))
                        {
                            Set(t, step, x, y, colour);
                            written++;
                        }
            }
            return Commit(t, step) ? written : 0;
        }

        /// <summary>The panel's swatches: from the page, or imported from a .gpl or.hex file.</summary>
        public static readonly List<Color32> Palette = new List<Color32>();

        /// <summary>The target page's distinct colours with alpha above 0, most used first (ties by RGBA value),
        /// at most <paramref name="max"/>.</summary>
        public static List<Color32> PagePalette(int max = 64)
        {
            var counts = new Dictionary<uint, int>();
            Color32[] px = Current?.Work;
            if (px == null)
                return new List<Color32>();
            foreach (Color32 c in px)
            {
                if (c.a == 0) continue;
                uint key = (uint)c.r << 24 | (uint)c.g << 16 | (uint)c.b << 8 | c.a;
                counts.TryGetValue(key, out int n);
                counts[key] = n + 1;
            }
            return counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(max)
                .Select(kv => new Color32((byte)(kv.Key >> 24), (byte)(kv.Key >> 16), (byte)(kv.Key >> 8), (byte)kv.Key)).ToList();
        }

        /// <summary>Reads a GIMP palette (.gpl: "GIMP Palette", then "R G B [name]" rows; '#' comments, Name: and
        /// Columns: lines skipped) or a .hex palette (one RRGGBB or RRGGBBAA per line, '#' optional). Null on success,
        /// else the first bad line.</summary>
        public static string ReadPalette(string path, out List<Color32> colours)
        {
            colours = new List<Color32>();
            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch (Exception e) { return e.Message; }
            bool gpl = path.EndsWith(".gpl", StringComparison.OrdinalIgnoreCase);
            if (!gpl && !path.EndsWith(".hex", StringComparison.OrdinalIgnoreCase))
                return "not a .gpl or .hex file";
            bool header = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (gpl)
                {
                    if (!header)
                    {
                        if (line != "GIMP Palette") return $"line {i + 1}: a .gpl starts with \"GIMP Palette\"";
                        header = true;
                        continue;
                    }
                    if (line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith("Name:", StringComparison.Ordinal) || line.StartsWith("Columns:", StringComparison.Ordinal))
                        continue;
                    string[] f = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length < 3 || !byte.TryParse(f[0], out byte r) || !byte.TryParse(f[1], out byte g) || !byte.TryParse(f[2], out byte b))
                        return $"line {i + 1}: want R G B (0-255): {line}";
                    colours.Add(new Color32(r, g, b, 255));
                }
                else
                {
                    string h = line.StartsWith("#", StringComparison.Ordinal) ? line.Substring(1) : line;
                    if ((h.Length != 6 && h.Length != 8) || !uint.TryParse(h, System.Globalization.NumberStyles.HexNumber, null, out uint v))
                        return $"line {i + 1}: want RRGGBB or RRGGBBAA: {line}";
                    if (h.Length == 6) v = v << 8 | 0xff;
                    colours.Add(new Color32((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v));
                }
            }
            return colours.Count > 0 ? null : "no colours in the file";
        }

        /// <summary>The raw texel (unlit, as the page stores it) under <paramref name="world"/>, inside the target
        /// rectangle only. Changes nothing.</summary>
        public static bool Pick(Vector2 world, out Color32 colour)
        {
            colour = default;
            Target t = Current;
            if (t == null || !WorldToTexel(world, out Vector2 p))
                return false;
            int x = Mathf.FloorToInt(p.x), y = Mathf.FloorToInt(p.y);
            if (!t.Rect.Contains(new Vector2Int(x, y)))
                return false;
            colour = t.Work[y * t.Page.width + x];
            return true;
        }

        /// <summary>Writes one texel of the working copy, keeping its tile's before state in <paramref name="step"/>.</summary>
        private static void Set(Target t, Step step, int x, int y, Color32 colour)
        {
            int key = (y / Tile) * ((t.Page.width + Tile - 1) / Tile) + x / Tile;
            if (!step.Before.ContainsKey(key))
                step.Before[key] = ReadTile(t, key);
            t.Work[y * t.Page.width + x] = colour;
        }

        /// <summary>Records the step's after state, makes it the newest undo step and shows it. False if it wrote nothing.</summary>
        private static bool Commit(Target t, Step step)
        {
            // A linework layer's pixels are drawn from its lines (Linework.Render), so a fill, filter, paste or transform
            // would be drawn over by the next line edit: it is put back and refused here, the one point every pixel op ends in.
            if (step.Before.Count > 0 && Linework.Of(t) != null)
            {
                foreach (var kv in step.Before) WriteTile(t, kv.Key, kv.Value);
                Push(t);
                Unsaved = SavedMark.Off(undo);
                Drops.Refused = "a linework layer takes only pen and eraser lines (Layer > Rasterize Linework first)";
                return false;
            }
            return Record(t, step);
        }

        /// <summary>Commit without the linework check: Linework.Render's own redraw and the Dropped steps.</summary>
        private static bool Record(Target t, Step step)
        {
            if (step.Before.Count == 0)
                return false;
            Mask.OnCommit(t, step);
            foreach (int key in step.Before.Keys)
                step.After[key] = ReadTile(t, key);
            undo.Add(step);
            redo.Clear();
            Push(t);
            return true;
        }

        private static int Stamp(Target t, Step step, int cx, int cy, Color32 colour, int size, bool round)
        {
            int lo = -(size - 1) / 2, hi = size / 2, n = 0;
            float r = size / 2f;
            for (int oy = lo; oy <= hi; oy++)
                for (int ox = lo; ox <= hi; ox++)
                {
                    if (round && size > 2 && (ox + 0.5f - (hi + lo) / 2f) * (ox + 0.5f - (hi + lo) / 2f) + (oy + 0.5f - (hi + lo) / 2f) * (oy + 0.5f - (hi + lo) / 2f) > r * r)
                        continue;
                    int px = cx + ox, py = cy + oy;
                    if (!Editable(t, px, py))
                        continue;
                    Color32 put = colour;
                    if (Fx.Preserve)
                    {
                        byte oa = t.Work[py * t.Page.width + px].a;
                        if (oa == 0 || colour.a == 0) continue;
                        put.a = oa;
                    }
                    Set(t, step, px, py, put);
                    n++;
                }
            return n;
        }

        private static RectInt TileRect(Target t, int key)
        {
            int across = (t.Page.width + Tile - 1) / Tile;
            int x = (key % across) * Tile, y = (key / across) * Tile;
            return new RectInt(x, y, Math.Min(Tile, t.Page.width - x), Math.Min(Tile, t.Page.height - y));
        }

        private static Color32[] ReadTile(Target t, int key)
        {
            RectInt r = TileRect(t, key);
            var px = new Color32[r.width * r.height];
            for (int j = 0; j < r.height; j++)
                Array.Copy(t.Work, (r.y + j) * t.Page.width + r.x, px, j * r.width, r.width);
            return px;
        }

        private static void WriteTile(Target t, int key, Color32[] px)
        {
            RectInt r = TileRect(t, key);
            for (int j = 0; j < r.height; j++)
                Array.Copy(px, j * r.width, t.Work, (r.y + j) * t.Page.width + r.x, r.width);
        }

        /// <summary>Writes the target rectangle of the working copy into the live page and regenerates its mips.</summary>
        /// <summary>True once a stroke, fill, undo or redo changed the live page after its last save. The
        /// The studio (KanimStudio) reloads from disk, so it refuses while this is set.</summary>
        public static bool Unsaved { get; private set; }

        private static void Push(Target t)
        {
            Unsaved = true;
            RectInt r = t.Rect;
            var block = new Color32[r.width * r.height];
            for (int j = 0; j < r.height; j++)
                Array.Copy(t.Work, (r.y + j) * t.Page.width + r.x, block, j * r.width, r.width);
            Upload(t, block);
        }

        /// <summary>Writes <paramref name="block"/> (the target rectangle, mip 0) into the live page and rebuilds only the
        /// mip texels under that rectangle (a 2x2 box average per level, read back from the level above it), then uploads
        /// without Unity's own mip pass. Apply(true) rebuilt every mip of the whole page (1024x512, 11 levels) on the CPU
        /// once per stroke segment, so a drag lagged.</summary>
        private static void Upload(Target t, Color32[] block)
        {
            Texture2D p = t.Page;
            RectInt r = t.Rect;
            p.SetPixels32(r.x, r.y, r.width, r.height, block, 0);
            int lx = r.x, ly = r.y, lw = r.width, lh = r.height;
            for (int m = 1; m < p.mipmapCount; m++)
            {
                int pw = Math.Max(1, p.width >> (m - 1)), ph = Math.Max(1, p.height >> (m - 1));
                int cw = Math.Max(1, p.width >> m), ch = Math.Max(1, p.height >> m);
                int nx0 = lx >> 1, ny0 = ly >> 1, nx1 = Math.Min(cw, (lx + lw + 1) >> 1), ny1 = Math.Min(ch, (ly + lh + 1) >> 1);
                if (nx1 <= nx0 || ny1 <= ny0) break;
                int sx0 = nx0 * 2, sy0 = ny0 * 2, sw = Math.Min(pw, nx1 * 2) - sx0, sh = Math.Min(ph, ny1 * 2) - sy0;
                Color[] src = p.GetPixels(sx0, sy0, sw, sh, m - 1);
                int dw = nx1 - nx0, dh = ny1 - ny0;
                var dst = new Color[dw * dh];
                for (int j = 0; j < dh; j++)
                    for (int i = 0; i < dw; i++)
                    {
                        int x0 = Math.Min(2 * i, sw - 1), x1 = Math.Min(2 * i + 1, sw - 1), y0 = Math.Min(2 * j, sh - 1), y1 = Math.Min(2 * j + 1, sh - 1);
                        dst[j * dw + i] = (src[y0 * sw + x0] + src[y0 * sw + x1] + src[y1 * sw + x0] + src[y1 * sw + x1]) * 0.25f;
                    }
                p.SetPixels(nx0, ny0, dw, dh, dst, m);
                lx = nx0; ly = ny0; lw = dw; lh = dh;
            }
            p.Apply(false);
        }

        /// <summary>A filter dialog's live preview: the page shows
        /// <c>f</c> over the editable, not clear texels of the working copy, which is left as it was (no undo step, not
        /// Unsaved). End puts the working copy back on the page; OK then commits the filter for real.</summary>
        public static class Preview
        {
            private static Target on;

            public static bool Show(Func<Color32, Color32> f)
            {
                Target t = Current;
                if (on != null && on != t) End();
                if (t == null || f == null || t.Page == null) return false;
                on = t;
                RectInt r = t.Rect;
                int w = t.Page.width;
                var block = new Color32[r.width * r.height];
                for (int j = 0; j < r.height; j++)
                    for (int i = 0; i < r.width; i++)
                    {
                        int x = r.x + i, y = r.y + j;
                        Color32 c = t.Work[y * w + x];
                        if (c.a != 0 && Editable(t, x, y)) { Color32 o = f(c); o.a = c.a; c = o; }
                        block[j * r.width + i] = c;
                    }
                Upload(t, block);
                return true;
            }

            public static void End()
            {
                Target t = on;
                on = null;
                if (t == null || t.Page == null) return;
                RectInt r = t.Rect;
                var block = new Color32[r.width * r.height];
                for (int j = 0; j < r.height; j++)
                    Array.Copy(t.Work, (r.y + j) * t.Page.width + r.x, block, j * r.width, r.width);
                Upload(t, block);
            }
        }

        private static readonly HashSet<Step> beforeConversion = new HashSet<Step>();

        internal static void ConversionBoundary(string name)
        {
            if (Current?.Name != name) return;
            beforeConversion.UnionWith(undo);
            beforeConversion.UnionWith(redo);
            // The transaction copied these same pixels; Begin keeps the steps while rebinding their target.
            if (Current.Controller != null) Begin(Current.Controller, Current.Element);
        }

        public static bool Undo()
        {
            if (undo.Count > 0 && beforeConversion.Contains(undo[undo.Count - 1]))
            { Drops.Refused = "cannot undo past Convert to KANIM2; pre-conversion history is retained"; return false; }
            Target t = Current;
            if (t == null || undo.Count == 0)
                return false;
            Step s = undo[undo.Count - 1];
            undo.RemoveAt(undo.Count - 1);
            foreach (var kv in s.Before) WriteTile(t, kv.Key, kv.Value);
            Restored(s, true);
            Mask.Replayed(s, true);
            Linework.Replayed(s, true);
            redo.Add(s);
            Push(t);
            MultiX.PushTiles(t, s.Before);
            Unsaved = SavedMark.Off(undo);
            return true;
        }

        public static bool Redo()
        {
            if (redo.Count > 0 && beforeConversion.Contains(redo[redo.Count - 1]))
            { Drops.Refused = "cannot redo pre-conversion paint after Convert to KANIM2"; return false; }
            Target t = Current;
            if (t == null || redo.Count == 0)
                return false;
            Step s = redo[redo.Count - 1];
            redo.RemoveAt(redo.Count - 1);
            foreach (var kv in s.After) WriteTile(t, kv.Key, kv.Value);
            Restored(s, false);
            Mask.Replayed(s, false);
            Linework.Replayed(s, false);
            undo.Add(s);
            Push(t);
            MultiX.PushTiles(t, s.Before);
            Unsaved = SavedMark.Off(undo);
            return true;
        }

        /// <summary>Encodes the page as PNG over the folder's matching page file (pages in the ordinal file
        /// order KMod.Mod.LoadAnimation and the reloader read them) and reloads the folder (pixels only, in
        /// place). Null on success.</summary>
        public static string Save()
        {
            Target t = Current;
            if (t == null)
                return "nothing to save: pick an element to paint first";
            // kanim2: a kanim2 file's page is the one its pages: names, not the folder's n-th png.
            bool kanim2 = Kanim2Save.Holds(t.Name, t.Folder);
            if (kanim2 && Kanim2Save.IsPack(t.Name))
            {
                // kanim2: an atlas: pack page is composed at load; the paint goes into the frame images it came from.
                string why = Kanim2Save.SavePackPaint(t, out string packLine);
                if (why != null)
                    return why;
                Mask.Persist(t);
                Linework.Persist(t);
                LiveLog.Write(packLine);
                Unsaved = false;
                SavedMark.Top = undo.Count == 0 ? null : undo[undo.Count - 1];
                string packReloaded = Kanim2Save.Reload(t.Controller, t.Name, KanimScrub.Frame);
                if (packReloaded == null) KanimStudio.Icon.Follow(t.Name);
                return packReloaded;
            }
            string path;
            if (kanim2)
            {
                path = Kanim2Save.PagePath(t.Name, t.PageIndex, out string why);
                if (path == null)
                    return why;
            }
            else
            {
                string[] pages = new DirectoryInfo(t.Folder).GetFiles("*.png")
                    .Where(f => !f.Name.StartsWith("._", StringComparison.Ordinal))
                    .OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => f.FullName).ToArray();
                if (t.PageIndex >= pages.Length)
                    return $"page {t.PageIndex} has no png in {t.Folder}";
                path = pages[t.PageIndex];
            }
            byte[] png = EncodeToPNG(t.Page);
            string tmp = path + ".tmp";
            KanimBackup.Before(path);
            File.WriteAllBytes(tmp, png);
            File.Copy(tmp, path, overwrite: true);
            File.Delete(tmp);
            Mask.Persist(t);
            Linework.Persist(t);
            LiveLog.Write($"LIVEDEV-KANIM-PAINT name={t.Name} page={t.PageIndex} saved={path} bytes={png.Length}");
            Unsaved = false;
            SavedMark.Top = undo.Count == 0 ? null : undo[undo.Count - 1];
            string reloaded = kanim2 ? Kanim2Save.Reload(t.Controller, t.Name, KanimScrub.Frame)
                : KanimEdit.ReloadFromFolder(t.Controller, t.Name, t.Folder, KanimScrub.Frame);
            if (reloaded == null) KanimStudio.Icon.Follow(t.Name); // a frame-mode build menu icon follows the paint
            return reloaded;
        }

        /// <summary>
        /// SAI batch 6: the whole-layer and selection commands on the target rectangle, and the free
        /// transform. Each write goes through Set and Commit, so every command is one undo step like a stroke. The selection
        /// is the rectangle <see cref="Selection"/>, or everything outside it when <see cref="Inverted"/> (Editable). A nested
        /// type, so the EnC watcher can add it to the running game (an added static field on KanimPaint itself is a rude edit).
        /// </summary>
        public static class Ops
        {
            /// <summary>Selection > Invert Selection: the editable texels are the target rectangle outside Selection.</summary>
            public static bool Inverted;

            /// <summary>Edit > Copy: the copied texels, ClipW x ClipH rows from the bottom row up (page order).</summary>
            public static Color32[] Clip;
            public static int ClipW, ClipH;

            /// <summary>The page texel (fractional, page order) under <paramref name="world"/> for target <paramref name="t"/>.</summary>
            public static bool TexelOf(Target t, Vector2 world, out Vector2 texel)
            {
                texel = default;
                if (t?.Page == null || !SymbolToWorld(t, out Matrix2x3 m)) return false;
                float det = m.m00 * m.m11 - m.m01 * m.m10;
                if (Math.Abs(det) < 1e-12f) return false;
                float wx = world.x - m.m02, wy = world.y - m.m12;
                float lx = (m.m11 * wx - m.m01 * wy) / det;
                float ly = (-m.m10 * wx + m.m00 * wy) / det;
                float u = t.UvMin.x + (lx - t.BboxMin.x) / (t.BboxMax.x - t.BboxMin.x) * (t.UvMax.x - t.UvMin.x);
                float v = t.UvMin.y + (ly - t.BboxMin.y) / (t.BboxMax.y - t.BboxMin.y) * (t.UvMax.y - t.UvMin.y);
                texel = new Vector2(u * t.Page.width, v * t.Page.height);
                return true;
            }

            /// <summary>The world point over fractional page texel (<paramref name="x"/>, <paramref name="y"/>) of target
            /// <paramref name="t"/> (a texel's centre is x + 0.5): the forward map of <see cref="TexelOf"/>.</summary>
            public static bool WorldOf(Target t, float x, float y, out Vector2 world)
            {
                world = default;
                if (t?.Page == null || !SymbolToWorld(t, out Matrix2x3 m)) return false;
                float u = x / t.Page.width, v = y / t.Page.height;
                float lx = t.BboxMin.x + (u - t.UvMin.x) / (t.UvMax.x - t.UvMin.x) * (t.BboxMax.x - t.BboxMin.x);
                float ly = t.BboxMin.y + (v - t.UvMin.y) / (t.UvMax.y - t.UvMin.y) * (t.BboxMax.y - t.BboxMin.y);
                Vector3 w = m * new Vector3(lx, ly, 0f);
                world = new Vector2(w.x, w.y);
                return true;
            }

            /// <summary>Writes <paramref name="colour"/> to every editable texel (Layer > Clear Layer with alpha 0, Layer > Fill
            /// Layer with the primary colour). One undo step; returns the texels written.</summary>
            public static int FillAll(Color32 colour)
            {
                Target t = Current;
                if (t == null) return 0;
                var step = new Step();
                int n = 0;
                for (int y = t.Rect.y; y < t.Rect.yMax; y++)
                    for (int x = t.Rect.x; x < t.Rect.xMax; x++)
                    {
                        if (!Editable(t, x, y)) continue;
                        Color32 c = t.Work[y * t.Page.width + x];
                        if (c.r == colour.r && c.g == colour.g && c.b == colour.b && c.a == colour.a) continue;
                        Set(t, step, x, y, colour);
                        n++;
                    }
                return Commit(t, step) ? n : 0;
            }

            /// <summary>The rectangle Copy, Cut and Transform take: the selection, else the whole target rectangle. False
            /// for an inverted selection (not a rectangle).</summary>
            public static bool Area(out RectInt r)
            {
                r = default;
                if (Current == null || (Inverted && Selection != null)) return false;
                r = Selection ?? Current.Rect;
                return true;
            }

            /// <summary>Edit > Copy: the area's texels into <see cref="Clip"/>. False with nothing to copy.</summary>
            public static bool Copy()
            {
                if (!Area(out RectInt r)) return false;
                Target t = Current;
                Clip = new Color32[r.width * r.height];
                for (int j = 0; j < r.height; j++)
                    Array.Copy(t.Work, (r.y + j) * t.Page.width + r.x, Clip, j * r.width, r.width);
                // A lasso or wand selection copies only its shape; the rest of its rectangle is clear.
                if (SelMask.On)
                    for (int j = 0; j < r.height; j++)
                        for (int i = 0; i < r.width; i++)
                            if (!SelMask.In(r.x + i, r.y + j)) Clip[j * r.width + i] = new Color32(0, 0, 0, 0);
                ClipW = r.width; ClipH = r.height;
                return true;
            }

            /// <summary>Edit > Cut: Copy, then the area cleared to alpha 0 (one undo step). Returns the texels cleared, -1 if
            /// nothing was copied.</summary>
            public static int Cut()
            {
                if (!Copy()) return -1;
                return FillAll(new Color32(0, 0, 0, 0));
            }

            /// <summary>Edit > Paste: <see cref="Clip"/> written with its top-left at the area's top-left (the page runs
            /// bottom row up, so the top is yMax), clipped to the target rectangle, ignoring the selection; the pasted span
            /// becomes the selection, ready for Transform. One undo step; returns the texels written, -1 with an empty clip.</summary>
            public static int Paste()
            {
                Target t = Current;
                if (t == null || Clip == null) return -1;
                RectInt a = Selection != null && !Inverted ? Selection.Value : t.Rect;
                int x0 = a.x, y0 = a.yMax - ClipH;
                var step = new Step();
                int n = 0;
                for (int j = 0; j < ClipH; j++)
                    for (int i = 0; i < ClipW; i++)
                    {
                        int x = x0 + i, y = y0 + j;
                        if (!t.Rect.Contains(new Vector2Int(x, y))) continue;
                        Color32 c = Clip[j * ClipW + i];
                        if (c.a == 0) continue;
                        Set(t, step, x, y, c);
                        n++;
                    }
                var span = new RectInt(x0, y0, ClipW, ClipH);
                int sx0 = Math.Max(span.x, t.Rect.x), sy0 = Math.Max(span.y, t.Rect.y);
                int sx1 = Math.Min(span.xMax, t.Rect.xMax), sy1 = Math.Min(span.yMax, t.Rect.yMax);
                if (sx1 > sx0 && sy1 > sy0) { Selection = new RectInt(sx0, sy0, sx1 - sx0, sy1 - sy0); Inverted = false; }
                return Commit(t, step) ? n : 0;
            }

            /// <summary>Straight-alpha "over": <paramref name="src"/> on top of <paramref name="dst"/>.</summary>
            public static Color32 Over(Color32 src, Color32 dst)
            {
                float sa = src.a / 255f, da = dst.a / 255f, a = sa + da * (1f - sa);
                if (a <= 0f) return new Color32(0, 0, 0, 0);
                byte Ch(byte s, byte d) => (byte)Mathf.Clamp(Mathf.RoundToInt((s * sa + d * da * (1f - sa)) / a), 0, 255);
                return new Color32(Ch(src.r, dst.r), Ch(src.g, dst.g), Ch(src.b, dst.b), (byte)Mathf.Clamp(Mathf.RoundToInt(a * 255f), 0, 255));
            }

            /// <summary>Layer > Merge Down: <paramref name="upper"/>'s texels drawn over the current target (the layer below)
            /// through both symbols' world matrices, nearest texel, into the current target's rectangle. One undo step.
            /// Returns the texels written; <paramref name="lost"/> counts the upper's visible texels that fall outside the
            /// lower rectangle (a kanim layer is its symbol frame, not a full canvas).</summary>
            public static int Merge(Target upper, out int lost)
            {
                lost = 0;
                Target t = Current;
                if (t == null || upper?.Work == null) return 0;
                var step = new Step();
                int n = 0, uw = upper.Page.width;
                for (int y = t.Rect.y; y < t.Rect.yMax; y++)
                    for (int x = t.Rect.x; x < t.Rect.xMax; x++)
                    {
                        if (!WorldOf(t, x + 0.5f, y + 0.5f, out Vector2 w) || !TexelOf(upper, w, out Vector2 q)) continue;
                        int ux = Mathf.FloorToInt(q.x), uy = Mathf.FloorToInt(q.y);
                        if (!upper.Rect.Contains(new Vector2Int(ux, uy))) continue;
                        Color32 s = upper.Work[uy * uw + ux];
                        if (s.a == 0) continue;
                        s = PaintFx.Apply(s, upper, ux, uy);
                        if (s.a == 0) continue;
                        Color32 d = t.Work[y * t.Page.width + x], o = Fx.Blend(s, d, Fx.MergeMode, Fx.MergeClip);
                        if (o.r == d.r && o.g == d.g && o.b == d.b && o.a == d.a) continue;
                        Set(t, step, x, y, o);
                        n++;
                    }
                for (int y = upper.Rect.y; y < upper.Rect.yMax; y++)
                    for (int x = upper.Rect.x; x < upper.Rect.xMax; x++)
                    {
                        if (upper.Work[y * uw + x].a == 0) continue;
                        if (!WorldOf(upper, x + 0.5f, y + 0.5f, out Vector2 w) || !TexelOf(t, w, out Vector2 q) ||
                            !t.Rect.Contains(new Vector2Int(Mathf.FloorToInt(q.x), Mathf.FloorToInt(q.y)))) lost++;
                    }
                return Commit(t, step) ? n : 0;
            }

            /// <summary>Layer > Flip Layer Horizontally / Vertically, Rotate a layer by 90 degrees CCW / CW: the area (the
            /// selection, else the target rectangle) mirrored or turned about its centre, <paramref name="kind"/> 0..3 as
            /// KanimStudio.CanvasOp. The page runs bottom row up, the way it shows, so a visual clockwise turn takes each
            /// texel from (-v, u) about the centre. A turn of a non-square area keeps what lands inside it and clears the rest.
            /// One undo step; returns the texels changed, -1 for an inverted selection or no target.</summary>
            public static int Remap(int kind)
            {
                Target t = Current;
                if (t == null || kind < 0 || kind > 3 || !Area(out RectInt r)) return -1;
                Color32[] was = (Color32[])t.Work.Clone();
                float cx = r.x + r.width / 2f, cy = r.y + r.height / 2f;
                int w = t.Page.width, n = 0;
                var step = new Step();
                for (int y = r.y; y < r.yMax; y++)
                    for (int x = r.x; x < r.xMax; x++)
                    {
                        float u = x + 0.5f - cx, v = y + 0.5f - cy, su = u, sv = v;
                        switch (kind)
                        {
                            case 0: su = -u; break;
                            case 1: sv = -v; break;
                            case 2: su = v; sv = -u; break;
                            case 3: su = -v; sv = u; break;
                        }
                        int sx = Mathf.FloorToInt(cx + su), sy = Mathf.FloorToInt(cy + sv);
                        Color32 c = r.Contains(new Vector2Int(sx, sy)) ? was[sy * w + sx] : new Color32(0, 0, 0, 0);
                        Color32 d = t.Work[y * w + x];
                        if (c.r == d.r && c.g == d.g && c.b == d.b && c.a == d.a) continue;
                        Set(t, step, x, y, c);
                        n++;
                    }
                return Commit(t, step) ? n : 0;
            }

            /// <summary>Puts a selection back after Begin on another layer cleared it (Copy by Selection, Transfer Down).</summary>
            public static void Restore(RectInt? selection, bool inverted) { Selection = selection; Inverted = inverted; }

            /// <summary>Filter > Hue and Saturation / Brightness and Contrast: <paramref name="f"/> applied to
            /// every editable texel that is not clear; alpha is kept. One undo step; returns the texels changed.</summary>
            public static int Filter(Func<Color32, Color32> f)
            {
                Target t = Current;
                if (t == null || f == null) return 0;
                var step = new Step();
                int n = 0, w = t.Page.width;
                for (int y = t.Rect.y; y < t.Rect.yMax; y++)
                    for (int x = t.Rect.x; x < t.Rect.xMax; x++)
                    {
                        if (!Editable(t, x, y)) continue;
                        Color32 c = t.Work[y * w + x];
                        if (c.a == 0) continue;
                        Color32 o = f(c);
                        o.a = c.a;
                        if (o.r == c.r && o.g == c.g && o.b == c.b) continue;
                        Set(t, step, x, y, o);
                        n++;
                    }
                return Commit(t, step) ? n : 0;
            }

            /// <summary>Layer > Luminance to Transparency: white becomes clear and every texel keeps its look
            /// over white (colour to alpha against white: the new alpha is the largest distance of a channel from white,
            /// the colour is un-mixed from white by it), times the texel's own alpha. Editable texels only; one undo
            /// step; returns the texels changed.</summary>
            public static int LuminanceToAlpha()
            {
                Target t = Current;
                if (t == null) return 0;
                var step = new Step();
                int n = 0, w = t.Page.width;
                for (int y = t.Rect.y; y < t.Rect.yMax; y++)
                    for (int x = t.Rect.x; x < t.Rect.xMax; x++)
                    {
                        if (!Editable(t, x, y)) continue;
                        Color32 c = t.Work[y * w + x];
                        if (c.a == 0) continue;
                        int d = Math.Max(255 - c.r, Math.Max(255 - c.g, 255 - c.b));
                        Color32 o;
                        if (d == 0) o = new Color32(0, 0, 0, 0);
                        else
                        {
                            float k = d / 255f;
                            byte Un(byte v) => (byte)Mathf.Clamp(Mathf.RoundToInt((v - 255f * (1f - k)) / k), 0, 255);
                            o = new Color32(Un(c.r), Un(c.g), Un(c.b), (byte)Mathf.RoundToInt(c.a * k));
                        }
                        if (o.r == c.r && o.g == c.g && o.b == c.b && o.a == c.a) continue;
                        Set(t, step, x, y, o);
                        n++;
                    }
                return Commit(t, step) ? n : 0;
            }

            /// <summary>Edit > Copy by Selection: <paramref name="layers"/> (bottom first) drawn over each other
            /// through their world matrices, nearest texel, onto the current target's grid over the area, into
            /// <see cref="Clip"/>. False for an inverted selection or no target.</summary>
            public static bool CopyMerged(List<Target> layers)
            {
                if (!Area(out RectInt r) || layers == null) return false;
                Target t = Current;
                var clip = new Color32[r.width * r.height];
                for (int j = 0; j < r.height; j++)
                    for (int i = 0; i < r.width; i++)
                    {
                        if (!WorldOf(t, r.x + i + 0.5f, r.y + j + 0.5f, out Vector2 world)) continue;
                        Color32 acc = new Color32(0, 0, 0, 0);
                        foreach (Target l in layers)
                        {
                            if (l?.Work == null || !TexelOf(l, world, out Vector2 q)) continue;
                            int lx = Mathf.FloorToInt(q.x), ly = Mathf.FloorToInt(q.y);
                            if (!l.Rect.Contains(new Vector2Int(lx, ly))) continue;
                            Color32 c = l.Work[ly * l.Page.width + lx];
                            if (c.a > 0) acc = Over(c, acc);
                        }
                        clip[j * r.width + i] = acc;
                    }
                Clip = clip;
                ClipW = r.width; ClipH = r.height;
                return true;
            }

            // ------------------------------------------------------------ Layer > Transform (Ctrl+T)

            /// <summary>The free transform in progress: the lifted texels Src (Box, page order), the page without them
            /// (Base), the page before (Orig), and the pose: Offset (texels), ScaleX / ScaleY, Angle (radians, about the
            /// box centre). Every pose change re-renders Base + the transformed Src into the working copy and shows it;
            /// Apply makes the change one undo step, Cancel puts Orig back.</summary>
            public static bool Active { get; private set; }
            public static RectInt Box;
            public static Vector2 Offset;
            public static float ScaleX = 1f, ScaleY = 1f, Angle;
            private static Color32[] src, baseWork, origWork;
            private static bool origUnsaved;
            private static Target xt;

            /// <summary>Starts a transform of the area (selection or whole rectangle). Null on success, else why.</summary>
            public static string StartTransform()
            {
                if (Active) return null;
                if (!Area(out RectInt r)) return Current == null ? "no layer targeted" : "transform needs a plain (not inverted) selection";
                Target t = Current;
                xt = t; Box = r; Offset = Vector2.zero; ScaleX = ScaleY = 1f; Angle = 0f;
                origWork = (Color32[])t.Work.Clone();
                origUnsaved = Unsaved;
                src = new Color32[r.width * r.height];
                for (int j = 0; j < r.height; j++)
                    Array.Copy(t.Work, (r.y + j) * t.Page.width + r.x, src, j * r.width, r.width);
                baseWork = (Color32[])t.Work.Clone();
                for (int j = 0; j < r.height; j++)
                    for (int i = 0; i < r.width; i++)
                        baseWork[(r.y + j) * t.Page.width + r.x + i] = new Color32(0, 0, 0, 0);
                Active = true;
                return null;
            }

            /// <summary>Where box point (<paramref name="bx"/>, <paramref name="by"/>) (page texels, untransformed) lands.</summary>
            public static Vector2 Forward(float bx, float by)
            {
                Vector2 c = Box.center;
                float dx = (bx - c.x) * ScaleX, dy = (by - c.y) * ScaleY, cs = Mathf.Cos(Angle), sn = Mathf.Sin(Angle);
                return new Vector2(c.x + Offset.x + cs * dx - sn * dy, c.y + Offset.y + sn * dx + cs * dy);
            }

            /// <summary>The untransformed box point that lands on page point <paramref name="p"/>.</summary>
            public static Vector2 Inverse(Vector2 p)
            {
                Vector2 c = Box.center;
                float dx = p.x - c.x - Offset.x, dy = p.y - c.y - Offset.y, cs = Mathf.Cos(Angle), sn = Mathf.Sin(Angle);
                float lx = cs * dx + sn * dy, ly = -sn * dx + cs * dy;
                return new Vector2(c.x + lx / (Math.Abs(ScaleX) < 1e-4f ? 1e-4f : ScaleX), c.y + ly / (Math.Abs(ScaleY) < 1e-4f ? 1e-4f : ScaleY));
            }

            /// <summary>Re-renders and shows the transform at the current pose (nearest texel, clipped to the target rectangle).</summary>
            public static void Render()
            {
                if (!Active || xt != Current || xt?.Page == null) { Drop(); return; }
                Target t = xt;
                int w = t.Page.width;
                for (int y = t.Rect.y; y < t.Rect.yMax; y++)
                    Array.Copy(baseWork, y * w + t.Rect.x, t.Work, y * w + t.Rect.x, t.Rect.width);
                for (int y = t.Rect.y; y < t.Rect.yMax; y++)
                    for (int x = t.Rect.x; x < t.Rect.xMax; x++)
                    {
                        Vector2 q = Inverse(new Vector2(x + 0.5f, y + 0.5f));
                        int i = Mathf.FloorToInt(q.x) - Box.x, j = Mathf.FloorToInt(q.y) - Box.y;
                        if (i < 0 || j < 0 || i >= Box.width || j >= Box.height) continue;
                        Color32 c = src[j * Box.width + i];
                        if (c.a == 0) continue;
                        t.Work[y * w + x] = Over(c, t.Work[y * w + x]);
                    }
                Push(t);
                MultiX.Render();
            }

            /// <summary>Enter: the transform as one undo step (tiles of the target rectangle, before = Orig). The selection
            /// follows the box's new bounds. Returns the texels that changed.</summary>
            public static int Apply()
            {
                if (!Active) return 0;
                Target t = xt;
                Active = false;
                if (t != Current || t?.Page == null) { Drop(); return 0; }
                int w = t.Page.width, n = 0, across = (w + Tile - 1) / Tile;
                var step = new Step();
                for (int ty = t.Rect.y / Tile; ty <= (t.Rect.yMax - 1) / Tile; ty++)
                    for (int tx = t.Rect.x / Tile; tx <= (t.Rect.xMax - 1) / Tile; tx++)
                    {
                        int key = ty * across + tx;
                        RectInt r = TileRect(t, key);
                        var before = new Color32[r.width * r.height];
                        bool changed = false;
                        for (int j = 0; j < r.height; j++)
                        {
                            Array.Copy(origWork, (r.y + j) * w + r.x, before, j * r.width, r.width);
                            for (int i = 0; i < r.width; i++)
                            {
                                Color32 a = origWork[(r.y + j) * w + r.x + i], b = t.Work[(r.y + j) * w + r.x + i];
                                if (a.r != b.r || a.g != b.g || a.b != b.b || a.a != b.a) { changed = true; n++; }
                            }
                        }
                        if (changed) step.Before[key] = before;
                    }
                Vector2[] k = { Forward(Box.xMin, Box.yMin), Forward(Box.xMax, Box.yMin), Forward(Box.xMin, Box.yMax), Forward(Box.xMax, Box.yMax) };
                int x0 = Math.Max(t.Rect.x, Mathf.FloorToInt(k.Min(v => v.x) + 0.01f)), x1 = Math.Min(t.Rect.xMax, Mathf.CeilToInt(k.Max(v => v.x) - 0.01f));
                int y0 = Math.Max(t.Rect.y, Mathf.FloorToInt(k.Min(v => v.y) + 0.01f)), y1 = Math.Min(t.Rect.yMax, Mathf.CeilToInt(k.Max(v => v.y) - 0.01f));
                if (Selection != null) { if (x1 > x0 && y1 > y0) Selection = new RectInt(x0, y0, x1 - x0, y1 - y0); else Selection = null; }
                MultiX.Apply(t, step.Before);
                src = baseWork = origWork = null;
                xt = null;
                if (step.Before.Count == 0) { Unsaved = origUnsaved; return 0; }
                Commit(t, step);
                return n;
            }

            /// <summary>Esc: the page as it was before the transform.</summary>
            public static void Cancel()
            {
                if (!Active) return;
                Target t = xt;
                Active = false;
                MultiX.Restore();
                if (t != null && t == Current && t.Page != null && origWork != null)
                {
                    Array.Copy(origWork, t.Work, t.Work.Length);
                    Push(t);
                    Unsaved = origUnsaved;
                }
                src = baseWork = origWork = null;
                xt = null;
            }

            /// <summary>Forgets a transform whose target went away (re-target, reload): nothing is written.</summary>
            private static void Drop()
            {
                MultiX.Restore();
                Active = false;
                src = baseWork = origWork = null;
                xt = null;
            }
        }

        /// <summary>
        /// Layer > Transform (Ctrl+T, and the Ctrl+drag move) over every
        /// selected layer. The primary layer (Current) is transformed by Ops as before; each other selected layer on the
        /// same page lifts the texels whose world point lies in the primary's lifted box (all of its rectangle with no
        /// selection) and follows the same pose through world space: its texel -> world -> primary texel -> Ops.Inverse ->
        /// world -> its texel, an affine map taken from three points per render. The others' changed tiles join the
        /// primary's undo step (Ops.Apply), and Undo / Redo upload tiles outside the current rectangle (PushTiles). Layers
        /// on another page, linework layers and masked layers are skipped. A nested type with no initializers so the EnC
        /// watcher can add it live.
        /// </summary>
        public static class MultiX
        {
            private static List<Target> others;
            private static List<bool[]> lifted;
            private static Target primary;
            private static Color32[] orig;
            public static int Count => others == null ? 0 : others.Count;

            /// <summary>Right after Ops.StartTransform: the other elements to carry along. Returns how many were taken;
            /// <paramref name="skipped"/> counts those left out (other page, linework, mask, not in the frame).</summary>
            public static int Start(List<int> elements, out int skipped)
            {
                skipped = 0;
                Clear();
                Target p = Current;
                if (!Ops.Active || p?.Page == null || elements == null || elements.Count == 0) return 0;
                if (Mask.Of(p) != null || Linework.Of(p) != null) { skipped = elements.Count; return 0; }
                KBatchedAnimController c = p.Controller;
                KBatchGroupData data = c != null ? KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID) : null;
                if (data == null || !data.TryGetFrame(c.GetCurrentFrameIndex(), out KAnim.Anim.Frame frame)) { skipped = elements.Count; return 0; }
                others = new List<Target>();
                lifted = new List<bool[]>();
                primary = p;
                orig = (Color32[])p.Work.Clone();
                for (int k = 0; k < elements.Count; k++)
                {
                    int el = elements[k];
                    Target o = Other(data, frame, p, el);
                    if (o == null || o.Rect.Overlaps(p.Rect) || Mask.Of(o) != null || Linework.Of(o) != null) { skipped++; continue; }
                    bool dup = false;
                    for (int j = 0; j < others.Count; j++) if (others[j].Rect.Equals(o.Rect)) dup = true;
                    if (dup) { skipped++; continue; }
                    bool[] lift = Lift(p, o);
                    if (lift == null) { skipped++; continue; }
                    others.Add(o);
                    lifted.Add(lift);
                }
                if (others.Count == 0) Clear();
                return Count;
            }

            /// <summary>A Target for element <paramref name="el"/> of the held frame on the primary's page (Begin's
            /// rectangle), sharing its working copy; null when it is on another page or not in the build.</summary>
            private static Target Other(KBatchGroupData data, KAnim.Anim.Frame frame, Target p, int el)
            {
                if (el < 0 || el >= frame.numElements || el == p.Element) return null;
                KAnim.Anim.FrameElement e = data.GetFrameElement(frame.firstElementIdx + el);
                KAnim.Build.Symbol sym = data.GetSymbol(e.symbol);
                int idx = sym?.frameLookup != null ? sym.GetFrameIdx(e.frame) : -1;
                if (idx < 0) return null;
                KAnim.Build.SymbolFrameInstance f = data.GetSymbolFrameInstance(idx);
                if (f.buildImageIdx < 0 || f.buildImageIdx >= data.textures.Count || data.textures[f.buildImageIdx] != p.Page) return null;
                Texture2D page = p.Page;
                int x0 = Mathf.RoundToInt(Mathf.Min(f.uvMin.x, f.uvMax.x) * page.width);
                int x1 = Mathf.RoundToInt(Mathf.Max(f.uvMin.x, f.uvMax.x) * page.width);
                int y0 = Mathf.RoundToInt(Mathf.Min(f.uvMin.y, f.uvMax.y) * page.height);
                int y1 = Mathf.RoundToInt(Mathf.Max(f.uvMin.y, f.uvMax.y) * page.height);
                return new Target
                {
                    Controller = p.Controller, Anim = p.Anim, Element = el, Page = page, PageIndex = p.PageIndex,
                    Rect = new RectInt(x0, y0, Math.Max(1, x1 - x0), Math.Max(1, y1 - y0)),
                    BboxMin = f.bboxMin, BboxMax = f.bboxMax, UvMin = f.uvMin, UvMax = f.uvMax,
                    Name = p.Name, Folder = p.Folder, Work = p.Work,
                };
            }

            /// <summary>The affine map of fractional page texels of <paramref name="a"/> to those of <paramref name="b"/>
            /// through world space, as origin and the images of the unit steps.</summary>
            private static bool Map(Target a, Target b, out Vector2 o, out Vector2 ux, out Vector2 uy)
            {
                o = ux = uy = default;
                if (!Ops.WorldOf(a, 0f, 0f, out Vector2 w0) || !Ops.WorldOf(a, 1f, 0f, out Vector2 w1) || !Ops.WorldOf(a, 0f, 1f, out Vector2 w2)) return false;
                if (!Ops.TexelOf(b, w0, out o) || !Ops.TexelOf(b, w1, out Vector2 t1) || !Ops.TexelOf(b, w2, out Vector2 t2)) return false;
                ux = t1 - o;
                uy = t2 - o;
                return true;
            }

            /// <summary>Texels of <paramref name="o"/> that move: all of them with no selection, else those whose centre
            /// lands inside the primary's box.</summary>
            private static bool[] Lift(Target p, Target o)
            {
                RectInt r = o.Rect;
                var lift = new bool[r.width * r.height];
                if (Selection == null)
                {
                    for (int i = 0; i < lift.Length; i++) lift[i] = true;
                    return lift;
                }
                if (!Map(o, p, out Vector2 m0, out Vector2 mx, out Vector2 my)) return null;
                RectInt box = Ops.Box;
                int any = 0;
                for (int j = 0; j < r.height; j++)
                    for (int i = 0; i < r.width; i++)
                    {
                        Vector2 q = m0 + mx * (r.x + i + 0.5f) + my * (r.y + j + 0.5f);
                        if (q.x >= box.xMin && q.x < box.xMax && q.y >= box.yMin && q.y < box.yMax) { lift[j * r.width + i] = true; any++; }
                    }
                return any > 0 ? lift : null;
            }

            /// <summary>After Ops.Render: every other layer drawn at the primary's pose.</summary>
            public static void Render()
            {
                if (others == null || primary == null || primary != Current || primary.Page == null) return;
                int w = primary.Page.width;
                for (int k = 0; k < others.Count; k++)
                {
                    Target o = others[k];
                    bool[] lift = lifted[k];
                    RectInt r = o.Rect;
                    // its texel -> primary texel (A), primary texel -> its texel (B)
                    if (!Map(o, primary, out Vector2 a0, out Vector2 ax, out Vector2 ay) || !Map(primary, o, out Vector2 b0, out Vector2 bx, out Vector2 by)) continue;
                    for (int j = 0; j < r.height; j++)
                        for (int i = 0; i < r.width; i++)
                        {
                            int at = (r.y + j) * w + r.x + i;
                            Color32 outc = lift[j * r.width + i] ? new Color32(0, 0, 0, 0) : orig[at];
                            Vector2 pt = a0 + ax * (r.x + i + 0.5f) + ay * (r.y + j + 0.5f);
                            Vector2 ps = Ops.Inverse(pt);
                            Vector2 os = b0 + bx * ps.x + by * ps.y;
                            int si = Mathf.FloorToInt(os.x) - r.x, sj = Mathf.FloorToInt(os.y) - r.y;
                            if (si >= 0 && sj >= 0 && si < r.width && sj < r.height && lift[sj * r.width + si])
                            {
                                Color32 c = orig[(r.y + sj) * w + r.x + si];
                                if (c.a > 0) outc = Ops.Over(c, outc);
                            }
                            o.Work[at] = outc;
                        }
                    Push(o);
                }
            }

            /// <summary>Inside Ops.Apply, before its step is committed: the others' changed tiles (before = the page at
            /// Start) join <paramref name="step"/>, so one undo takes back every layer.</summary>
            internal static void Apply(Target t, Dictionary<int, Color32[]> before)
            {
                if (others == null || primary != t || t?.Page == null) { Clear(); return; }
                int w = t.Page.width, across = (w + Tile - 1) / Tile;
                for (int k = 0; k < others.Count; k++)
                {
                    RectInt rr = others[k].Rect;
                    for (int ty = rr.y / Tile; ty <= (rr.yMax - 1) / Tile; ty++)
                        for (int tx = rr.x / Tile; tx <= (rr.xMax - 1) / Tile; tx++)
                        {
                            int key = ty * across + tx;
                            if (before.ContainsKey(key)) continue;
                            RectInt r = TileRect(t, key);
                            bool changed = false;
                            var was = new Color32[r.width * r.height];
                            for (int j = 0; j < r.height; j++)
                            {
                                Array.Copy(orig, (r.y + j) * w + r.x, was, j * r.width, r.width);
                                for (int i = 0; i < r.width && !changed; i++)
                                {
                                    Color32 a = orig[(r.y + j) * w + r.x + i], b = t.Work[(r.y + j) * w + r.x + i];
                                    if (a.r != b.r || a.g != b.g || a.b != b.b || a.a != b.a) changed = true;
                                }
                            }
                            if (changed) before[key] = was;
                        }
                }
                LiveLog.Write($"studio transform: {others.Count} more layer(s) carried, step tiles {before.Count}");
                Clear();
            }

            /// <summary>Ops.Cancel / Ops.Drop: the others' rectangles as they were at Start.</summary>
            public static void Restore()
            {
                if (others != null && orig != null)
                    for (int k = 0; k < others.Count; k++)
                    {
                        Target o = others[k];
                        if (o.Page == null || o.Work.Length != orig.Length) continue;
                        RectInt r = o.Rect;
                        int w = o.Page.width;
                        for (int j = 0; j < r.height; j++)
                            Array.Copy(orig, (r.y + j) * w + r.x, o.Work, (r.y + j) * w + r.x, r.width);
                        Push(o);
                    }
                Clear();
            }

            private static void Clear()
            {
                others = null;
                lifted = null;
                primary = null;
                orig = null;
            }

            /// <summary>Undo / Redo: the tiles of <paramref name="tiles"/> outside the current rectangle (a multi-layer
            /// transform's other layers) go to the live page too; Push uploads only the target rectangle.</summary>
            internal static void PushTiles(Target t, Dictionary<int, Color32[]> tiles)
            {
                if (t?.Page == null || tiles == null) return;
                foreach (int key in tiles.Keys)
                {
                    RectInt r = TileRect(t, key);
                    if (r.xMin >= t.Rect.xMin && r.yMin >= t.Rect.yMin && r.xMax <= t.Rect.xMax && r.yMax <= t.Rect.yMax) continue;
                    var tile = new Target { Page = t.Page, Work = t.Work, Rect = r };
                    var block = new Color32[r.width * r.height];
                    for (int j = 0; j < r.height; j++)
                        Array.Copy(t.Work, (r.y + j) * t.Page.width + r.x, block, j * r.width, r.width);
                    Upload(tile, block);
                }
            }
        }

        /// <summary>
        /// Layer > Layer Mask. A kanim cannot mask live, so the mask is baked: the page shows
        /// the layer's original texels with alpha times the mask (0 hides, 255 shows), and the original plus the mask stay
        /// in a sidecar, <c>&lt;mod&gt;/livedev-defs/&lt;kanim&gt;.masks/</c> (index.txt plus &lt;key&gt;.orig.png and
        /// &lt;key&gt;.mask.png), written when the page is saved. Every page write passes through Commit, which hands the
        /// changed texels here (OnCommit): while <see cref="Editing"/> a texel's new colour sets the mask (its luminance
        /// times its alpha: black or the eraser hides, white shows), otherwise it sets the original; the page texel is then
        /// rebaked. Each committed step keeps the whole mask state before and after it, so Undo and Redo put it back.
        /// Apply keeps the page as shown and drops the mask; Delete writes the original back as one undo step.
        /// </summary>
        public static class Mask
        {
            public sealed class Data
            {
                public string Kanim, Key, Root;
                public int Page;
                public RectInt Rect;
                public Color32[] Orig;
                public byte[] M;
            }

            private sealed class Snap
            {
                public Data D;
                public Color32[] O0, O1;
                public byte[] M0, M1;
            }

            public static readonly List<Data> All = new List<Data>();
            public static bool Editing;
            private static readonly Dictionary<object, Snap> history = new Dictionary<object, Snap>();
            private static readonly HashSet<string> loaded = new HashSet<string>();

            public static Data Of(Target t) =>
                t == null ? null : All.Find(d => d.Kanim == t.Name && d.Page == t.PageIndex && d.Rect.Equals(t.Rect));

            public static Data Find(string kanim, string key) => All.Find(d => d.Kanim == kanim && d.Key == key);

            /// <summary>True while the current target has a mask and strokes paint it.</summary>
            public static bool PaintsMask => Editing && Of(Current) != null;

            private static string RootOf(string folder)
            {
                string unix = folder.Replace('\\', '/');
                int at = unix.LastIndexOf("/anim/", StringComparison.Ordinal);
                return at >= 0 ? folder.Substring(0, at) : Path.GetDirectoryName(Path.GetDirectoryName(folder));
            }

            private static string Dir(string root, string kanim) => Path.Combine(Path.Combine(root, "livedev-defs"), kanim + ".masks");

            /// <summary>Layer > Create Layer Mask: a mask that shows everything, on the current target, named
            /// <paramref name="key"/> (the screen passes symbol_frame). Starts mask editing. Null on success, else why.</summary>
            public static string Create(string key)
            {
                Target t = Current;
                if (t == null) return "select a layer first";
                if (Of(t) != null) return "the layer already has a mask";
                if (Linework.Of(t) != null) return "a linework layer cannot take a mask (Rasterize Linework first)";
                if (string.IsNullOrEmpty(key) || key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "bad mask name " + key;
                RectInt r = t.Rect;
                var d = new Data { Kanim = t.Name, Key = key, Root = RootOf(t.Folder), Page = t.PageIndex, Rect = r, Orig = new Color32[r.width * r.height], M = new byte[r.width * r.height] };
                for (int j = 0; j < r.height; j++)
                    Array.Copy(t.Work, (r.y + j) * t.Page.width + r.x, d.Orig, j * r.width, r.width);
                for (int i = 0; i < d.M.Length; i++) d.M[i] = 255;
                All.RemoveAll(o => o.Kanim == t.Name && o.Key == key);
                All.Add(d);
                Editing = true;
                Unsaved = true;
                Dropped(t, new Step(), new Created { Data = d });
                return null;
            }

            /// <summary>Layer > Apply Layer Mask: the page keeps what it shows; the mask and the hidden texels are dropped.</summary>
            public static string Apply()
            {
                Data d = Of(Current);
                if (d == null) return "the layer has no mask";
                All.Remove(d);
                Editing = false;
                Unsaved = true;
                Dropped(Current, new Step(), d);
                return null;
            }

            /// <summary>Layer > Delete Layer Mask: the original texels go back on the page (one undo step) and the mask is dropped.
            /// Returns the texels changed, or -1 with no mask.</summary>
            public static int Delete()
            {
                Target t = Current;
                Data d = Of(t);
                if (d == null) return -1;
                All.Remove(d);
                Editing = false;
                Unsaved = true;
                var step = new Step();
                int n = 0, w = t.Page.width;
                for (int j = 0; j < d.Rect.height; j++)
                    for (int i = 0; i < d.Rect.width; i++)
                    {
                        int x = d.Rect.x + i, y = d.Rect.y + j;
                        Color32 o = d.Orig[j * d.Rect.width + i], p = t.Work[y * w + x];
                        if (o.r == p.r && o.g == p.g && o.b == p.b && o.a == p.a) continue;
                        Set(t, step, x, y, o);
                        n++;
                    }
                Dropped(t, step, d);
                return n;
            }

            private static Color32 Baked(Data d, int li)
            {
                Color32 o = d.Orig[li];
                o.a = (byte)(o.a * d.M[li] / 255);
                return o;
            }

            /// <summary>Called by Commit before it records the step's after tiles: folds the step's changed texels into the
            /// mask or the original and rebakes them. A drag's later segments reuse the step, so a texel counts as changed
            /// against the step's after tile from the previous commit when there is one.</summary>
            internal static void OnCommit(Target t, object stepObj)
            {
                var step = (Step)stepObj;
                Data d = Of(t);
                if (d == null) return;
                history.TryGetValue(step, out Snap snap);
                if (snap == null || snap.D != d)
                    snap = new Snap { D = d, O0 = (Color32[])d.Orig.Clone(), M0 = (byte[])d.M.Clone() };
                int w = t.Page.width;
                foreach (var kv in step.Before)
                {
                    RectInt tr = TileRect(t, kv.Key);
                    Color32[] was = step.After.TryGetValue(kv.Key, out Color32[] after) ? after : kv.Value;
                    for (int j = 0; j < tr.height; j++)
                        for (int i = 0; i < tr.width; i++)
                        {
                            int x = tr.x + i, y = tr.y + j;
                            if (x < d.Rect.x || y < d.Rect.y || x >= d.Rect.xMax || y >= d.Rect.yMax) continue;
                            Color32 q = was[j * tr.width + i], p = t.Work[y * w + x];
                            if (p.r == q.r && p.g == q.g && p.b == q.b && p.a == q.a) continue;
                            int li = (y - d.Rect.y) * d.Rect.width + (x - d.Rect.x);
                            if (Editing) d.M[li] = (byte)((p.r * 299 + p.g * 587 + p.b * 114) / 1000 * p.a / 255);
                            else d.Orig[li] = p;
                            t.Work[y * w + x] = Baked(d, li);
                        }
                }
                snap.O1 = (Color32[])d.Orig.Clone();
                snap.M1 = (byte[])d.M.Clone();
                history[step] = snap;
            }

            /// <summary>Undo (<paramref name="back"/>) or Redo of <paramref name="step"/> puts its mask state back, while
            /// that mask is still on the layer.</summary>
            internal static void Replayed(object step, bool back)
            {
                if (!history.TryGetValue(step, out Snap s) || !All.Contains(s.D) || s.O1 == null) return;
                s.D.Orig = (Color32[])(back ? s.O0 : s.O1).Clone();
                s.D.M = (byte[])(back ? s.M0 : s.M1).Clone();
            }

            /// <summary>Reads the sidecar of kanim <paramref name="name"/> once per load of its pages (<paramref name="fresh"/>
            /// after Begin dropped the history: the page came from disk again).</summary>
            internal static void Sync(Target t, bool fresh)
            {
                if (t == null) return;
                if (fresh) { loaded.Remove(t.Name); history.Clear(); }
                if (!loaded.Add(t.Name)) return;
                All.RemoveAll(d => d.Kanim == t.Name);
                string root = RootOf(t.Folder), dir = Dir(root, t.Name), index = Path.Combine(dir, "index.txt");
                if (!File.Exists(index)) return;
                foreach (string line in File.ReadAllLines(index))
                {
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] f = line.Split('\t');
                    if (f.Length < 6) continue;
                    try
                    {
                        var r = new RectInt(int.Parse(f[2]), int.Parse(f[3]), int.Parse(f[4]), int.Parse(f[5]));
                        Texture2D o = Decode(File.ReadAllBytes(Path.Combine(dir, f[0] + ".orig.png")));
                        Texture2D m = Decode(File.ReadAllBytes(Path.Combine(dir, f[0] + ".mask.png")));
                        if (o == null || m == null || o.width != r.width || o.height != r.height || m.width != r.width || m.height != r.height)
                        {
                            LiveLog.Write("LIVEDEV-KANIM-MASK skip " + f[0] + ": size does not match " + r);
                            continue;
                        }
                        var d = new Data { Kanim = t.Name, Key = f[0], Root = root, Page = int.Parse(f[1]), Rect = r, Orig = o.GetPixels32(), M = new byte[r.width * r.height] };
                        Color32[] mp = m.GetPixels32();
                        for (int i = 0; i < mp.Length; i++) d.M[i] = mp[i].r;
                        All.Add(d);
                        UnityEngine.Object.Destroy(o);
                        UnityEngine.Object.Destroy(m);
                    }
                    catch (Exception ex)
                    {
                        LiveLog.Write("LIVEDEV-KANIM-MASK skip " + f[0] + ": " + ex.Message);
                    }
                }
                LiveLog.Write($"LIVEDEV-KANIM-MASK loaded {All.Count(d => d.Kanim == t.Name)} mask(s) for {t.Name} from {dir}");
            }

            /// <summary>Called by Save: writes kanim <paramref name="name"/>'s masks to its sidecar (each overwritten file
            /// backed up first) and removes the files of masks that are gone.</summary>
            internal static void Persist(Target t)
            {
                string root = RootOf(t.Folder), dir = Dir(root, t.Name), index = Path.Combine(dir, "index.txt");
                List<Data> mine = All.FindAll(d => d.Kanim == t.Name);
                if (mine.Count == 0 && !Directory.Exists(dir)) return;
                Directory.CreateDirectory(dir);
                var keep = new HashSet<string>(StringComparer.Ordinal) { "index.txt" };
                var lines = new List<string> { "# LiveDev kanim studio layer masks: key<TAB>page<TAB>x<TAB>y<TAB>w<TAB>h; key.orig.png is the layer under the mask, key.mask.png the mask (red channel)" };
                foreach (Data d in mine)
                {
                    lines.Add($"{d.Key}\t{d.Page}\t{d.Rect.x}\t{d.Rect.y}\t{d.Rect.width}\t{d.Rect.height}");
                    var o = new Texture2D(d.Rect.width, d.Rect.height, TextureFormat.RGBA32, false);
                    o.SetPixels32(d.Orig);
                    var mp = new Color32[d.M.Length];
                    for (int i = 0; i < mp.Length; i++) mp[i] = new Color32(d.M[i], d.M[i], d.M[i], 255);
                    var m = new Texture2D(d.Rect.width, d.Rect.height, TextureFormat.RGBA32, false);
                    m.SetPixels32(mp);
                    foreach (var (tex, ext) in new[] { (o, ".orig.png"), (m, ".mask.png") })
                    {
                        string path = Path.Combine(dir, d.Key + ext);
                        keep.Add(d.Key + ext);
                        KanimBackup.Before(path);
                        File.WriteAllBytes(path, EncodeToPNG(tex));
                        UnityEngine.Object.Destroy(tex);
                    }
                }
                KanimBackup.Before(index);
                File.WriteAllLines(index, lines);
                foreach (FileInfo f in new DirectoryInfo(dir).GetFiles())
                    if (!keep.Contains(f.Name)) { KanimBackup.Before(f.FullName); f.Delete(); }
                LiveLog.Write($"LIVEDEV-KANIM-MASK saved {mine.Count} mask(s) for {t.Name} to {dir}");
            }
        }

        /// <summary>SAI's linework layer (vector strokes): the layer keeps its strokes as vector lines (texel points
        /// relative to the layer rectangle, a colour and a width) and redraws its pixels from them on every edit, so the
        /// page always shows the lines. The eraser removes whole lines it touches. The lines live in a sidecar next to the
        /// kanim (root/livedev-defs/kanim.lines/index.txt) and are baked into the kanim pixels; Rasterize Linework drops
        /// them and leaves a plain layer.</summary>
        public static class Linework
        {
            public sealed class Line
            {
                public Color32 C;
                public int Size;
                public bool Round;
                public List<Vector2Int> P = new List<Vector2Int>();

                public Line Copy() => new Line { C = C, Size = Size, Round = Round, P = new List<Vector2Int>(P) };
            }

            public sealed class Data
            {
                public string Kanim, Key, Root;
                public int Page;
                public RectInt Rect;
                public List<Line> Lines = new List<Line>();
            }

            private sealed class Snap
            {
                public Data D;
                public List<Line> L0, L1;
            }

            public static readonly List<Data> All = new List<Data>();
            private static readonly Dictionary<object, Snap> history = new Dictionary<object, Snap>();
            private static readonly HashSet<string> loaded = new HashSet<string>();

            public static Data Of(Target t) =>
                t == null ? null : All.Find(d => d.Kanim == t.Name && d.Page == t.PageIndex && d.Rect.Equals(t.Rect));

            public static Data Find(string kanim, string key) => All.Find(d => d.Kanim == kanim && d.Key == key);

            private static List<Line> Clone(List<Line> l) => l.ConvertAll(x => x.Copy());

            private static string Dir(string root, string kanim) => Path.Combine(Path.Combine(root, "livedev-defs"), kanim + ".lines");

            /// <summary>The mod root above the kanim folder (as Mask's sidecar finds it).</summary>
            private static string LinesRoot(string folder)
            {
                string unix = folder.Replace('\\', '/');
                int at = unix.LastIndexOf("/anim/", StringComparison.Ordinal);
                return at >= 0 ? folder.Substring(0, at) : Path.GetDirectoryName(Path.GetDirectoryName(folder));
            }

            /// <summary>Makes the current target a linework layer named <paramref name="key"/> (symbol_frame). Its texels are
            /// cleared on the next edit, so the screen calls it on a new, empty layer. Null on success, else why.</summary>
            public static string Create(string key)
            {
                Target t = Current;
                if (t == null) return "select a layer first";
                if (Of(t) != null) return "the layer is already a linework layer";
                if (Mask.Of(t) != null) return "the layer has a layer mask";
                if (string.IsNullOrEmpty(key) || key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return "bad linework name " + key;
                All.RemoveAll(o => o.Kanim == t.Name && o.Key == key);
                var d = new Data { Kanim = t.Name, Key = key, Root = LinesRoot(t.Folder), Page = t.PageIndex, Rect = t.Rect };
                All.Add(d);
                Unsaved = true;
                Dropped(t, new Step(), new Created { Data = d });
                return null;
            }

            /// <summary>Layer > Rasterize Linework: the pixels stay, the lines are dropped.</summary>
            public static string Rasterize()
            {
                Data d = Of(Current);
                if (d == null) return "the layer is not a linework layer";
                All.Remove(d);
                Unsaved = true;
                Dropped(Current, new Step(), d);
                return null;
            }

            /// <summary>KanimPaint.Stroke on a linework layer: from texel <paramref name="a"/> to <paramref name="b"/>. A pen
            /// adds a line (a drag's later samples extend it); alpha 0 (the eraser) removes every line passing within the
            /// brush of <paramref name="b"/>. Redraws the layer; one undo step per drag. Returns the texels changed.</summary>
            internal static int Stroke(Target t, Data d, Vector2 a, Vector2 b, Color32 colour, int size, bool round, bool append)
            {
                Step step = new Step();
                if (append && undo.Count > 0 && redo.Count == 0)
                {
                    step = undo[undo.Count - 1];
                    undo.RemoveAt(undo.Count - 1);
                }
                history.TryGetValue(step, out Snap snap);
                if (snap == null || snap.D != d)
                    snap = new Snap { D = d, L0 = Clone(d.Lines) };
                var pa = new Vector2Int(Mathf.FloorToInt(a.x) - d.Rect.x, Mathf.FloorToInt(a.y) - d.Rect.y);
                var pb = new Vector2Int(Mathf.FloorToInt(b.x) - d.Rect.x, Mathf.FloorToInt(b.y) - d.Rect.y);
                if (colour.a == 0)
                {
                    float reach = Mathf.Max(1f, size / 2f + 0.5f);
                    d.Lines.RemoveAll(l => Near(l, pb, reach + l.Size / 2f));
                }
                else
                {
                    Line last = d.Lines.Count > 0 ? d.Lines[d.Lines.Count - 1] : null;
                    if (append && last != null && last.P[last.P.Count - 1] == pa)
                    {
                        if (pb != pa) last.P.Add(pb);
                    }
                    else
                        d.Lines.Add(new Line { C = colour, Size = size, Round = round, P = pa == pb ? new List<Vector2Int> { pa } : new List<Vector2Int> { pa, pb } });
                }
                int n = Render(t, d, step);
                snap.L1 = Clone(d.Lines);
                history[step] = snap;
                if (step.Before.Count == 0)
                {
                    Unsaved = true;
                    return 0;
                }
                return Record(t, step) ? n : 0;
            }

            private static bool Near(Line l, Vector2Int p, float r)
            {
                if (l.P.Count == 1) return (l.P[0] - p).sqrMagnitude <= r * r;
                for (int i = 1; i < l.P.Count; i++)
                {
                    Vector2 s = l.P[i - 1], e = l.P[i], q = p;
                    Vector2 se = e - s;
                    float k = se.sqrMagnitude < 1e-6f ? 0f : Mathf.Clamp01(Vector2.Dot(q - s, se) / se.sqrMagnitude);
                    if ((s + se * k - q).sqrMagnitude <= r * r) return true;
                }
                return false;
            }

            /// <summary>Draws the lines of <paramref name="d"/> into a clear buffer and writes the texels that differ from
            /// the page into <paramref name="step"/>. Returns the texels changed.</summary>
            private static int Render(Target t, Data d, Step step)
            {
                RectInt r = d.Rect;
                var buf = new Color32[r.width * r.height];
                foreach (Line l in d.Lines)
                {
                    if (l.P.Count == 1) Dab(buf, r, l.P[0].x, l.P[0].y, l);
                    for (int i = 1; i < l.P.Count; i++)
                    {
                        int x = l.P[i - 1].x, y = l.P[i - 1].y, x1 = l.P[i].x, y1 = l.P[i].y;
                        int dx = Math.Abs(x1 - x), sx = x < x1 ? 1 : -1, dy = -Math.Abs(y1 - y), sy = y < y1 ? 1 : -1, err = dx + dy;
                        while (true)
                        {
                            Dab(buf, r, x, y, l);
                            if (x == x1 && y == y1) break;
                            int e2 = 2 * err;
                            if (e2 >= dy) { err += dy; x += sx; }
                            if (e2 <= dx) { err += dx; y += sy; }
                        }
                    }
                }
                int n = 0, w = t.Page.width;
                for (int j = 0; j < r.height; j++)
                    for (int i = 0; i < r.width; i++)
                    {
                        Color32 q = buf[j * r.width + i], p = t.Work[(r.y + j) * w + r.x + i];
                        if (p.r == q.r && p.g == q.g && p.b == q.b && p.a == q.a) continue;
                        Set(t, step, r.x + i, r.y + j, q);
                        n++;
                    }
                return n;
            }

            private static void Dab(Color32[] buf, RectInt r, int cx, int cy, Line l)
            {
                // Centred on the texel's centre (the old disc sat half a texel off, KanimPaint.cs Dab mid), anti-aliased by Ink.Coverage.
                int size = Mathf.Clamp(l.Size, 1, Ink.MaxSize);
                float rad = size / 2f, ccx = size % 2 == 0 ? cx : cx + 0.5f, ccy = size % 2 == 0 ? cy : cy + 0.5f;
                int lo = -Mathf.CeilToInt(rad + 1f), hi = Mathf.CeilToInt(rad + 1f);
                for (int oy = lo; oy <= hi; oy++)
                    for (int ox = lo; ox <= hi; ox++)
                    {
                        int x = cx + ox, y = cy + oy;
                        if (x < 0 || y < 0 || x >= r.width || y >= r.height) continue;
                        float k = Ink.Coverage(x + 0.5f - ccx, y + 0.5f - ccy, rad, l.Round);
                        if (k <= 0.002f) continue;
                        Color32 o = buf[y * r.width + x];
                        if (o.a >= Mathf.RoundToInt(k * l.C.a)) continue;
                        buf[y * r.width + x] = new Color32(l.C.r, l.C.g, l.C.b, (byte)Mathf.RoundToInt(k * l.C.a));
                    }
            }

            /// <summary>Undo (<paramref name="back"/>) or Redo of <paramref name="step"/> puts its lines back.</summary>
            internal static void Replayed(object step, bool back)
            {
                if (!history.TryGetValue(step, out Snap s) || !All.Contains(s.D) || s.L1 == null) return;
                s.D.Lines = Clone(back ? s.L0 : s.L1);
            }

            /// <summary>Reads kanim <paramref name="t"/>.Name's lines once per load of its pages (see Mask.Sync).</summary>
            internal static void Sync(Target t, bool fresh)
            {
                if (t == null) return;
                if (fresh) { loaded.Remove(t.Name); history.Clear(); }
                if (!loaded.Add(t.Name)) return;
                All.RemoveAll(d => d.Kanim == t.Name);
                string root = LinesRoot(t.Folder), index = Path.Combine(Dir(root, t.Name), "index.txt");
                if (!File.Exists(index)) return;
                Data d = null;
                foreach (string line in File.ReadAllLines(index))
                {
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] f = line.Split('\t');
                    try
                    {
                        if (f[0] == "L" && f.Length >= 7)
                        {
                            d = new Data { Kanim = t.Name, Key = f[1], Root = root, Page = int.Parse(f[2]), Rect = new RectInt(int.Parse(f[3]), int.Parse(f[4]), int.Parse(f[5]), int.Parse(f[6])) };
                            All.Add(d);
                        }
                        else if (f[0] == "S" && f.Length >= 5 && d != null)
                        {
                            string[] c = f[1].Split(',');
                            var l = new Line { C = new Color32(byte.Parse(c[0]), byte.Parse(c[1]), byte.Parse(c[2]), byte.Parse(c[3])), Size = int.Parse(f[2]), Round = f[3] == "1" };
                            foreach (string pt in f[4].Split(' '))
                            {
                                string[] xy = pt.Split(',');
                                if (xy.Length == 2) l.P.Add(new Vector2Int(int.Parse(xy[0]), int.Parse(xy[1])));
                            }
                            if (l.P.Count > 0) d.Lines.Add(l);
                        }
                    }
                    catch (Exception ex)
                    {
                        LiveLog.Write("LIVEDEV-KANIM-LINES skip line '" + line + "': " + ex.Message);
                    }
                }
                LiveLog.Write($"LIVEDEV-KANIM-LINES loaded {All.Count(x => x.Kanim == t.Name)} linework layer(s) for {t.Name} from {index}");
            }

            /// <summary>Called by Save: writes the kanim's lines to its sidecar (the old index backed up first); no linework
            /// layer left leaves a header-only index.</summary>
            internal static void Persist(Target t)
            {
                string dir = Dir(LinesRoot(t.Folder), t.Name), index = Path.Combine(dir, "index.txt");
                List<Data> mine = All.FindAll(d => d.Kanim == t.Name);
                if (mine.Count == 0 && !Directory.Exists(dir)) return;
                Directory.CreateDirectory(dir);
                var lines = new List<string> { "# LiveDev kanim studio linework: L<TAB>key<TAB>page<TAB>x<TAB>y<TAB>w<TAB>h, then its lines S<TAB>r,g,b,a<TAB>size<TAB>round<TAB>x,y x,y ... (texels from the layer's corner)" };
                foreach (Data d in mine)
                {
                    lines.Add($"L\t{d.Key}\t{d.Page}\t{d.Rect.x}\t{d.Rect.y}\t{d.Rect.width}\t{d.Rect.height}");
                    foreach (Line l in d.Lines)
                        lines.Add($"S\t{l.C.r},{l.C.g},{l.C.b},{l.C.a}\t{l.Size}\t{(l.Round ? 1 : 0)}\t" + string.Join(" ", l.P.Select(p => p.x + "," + p.y)));
                }
                KanimBackup.Before(index);
                File.WriteAllLines(index, lines);
                LiveLog.Write($"LIVEDEV-KANIM-LINES saved {mine.Count} linework layer(s) for {t.Name} to {index}");
            }
        }

        /// <summary>The raw view's UVs for rectangle <paramref name="r"/> of the target page, top-left first. Klei's ImGui
        /// renderer binds textures flipped in y (ImGuiRenderer.BindTexture flip_y), so v runs down from the page's top
        /// row, the same mapping ImGuiEx.ImageButton gives a sprite rect.</summary>
        public static void RawUv(Target t, RectInt r, out Vector2 uv0, out Vector2 uv1)
        {
            float w = t.Page.width, h = t.Page.height;
            uv0 = new Vector2(r.xMin / w, 1f - r.yMax / h);
            uv1 = new Vector2(r.xMax / w, 1f - r.yMin / h);
        }

        /// <summary>The PNG file of the target's page on disk, or null.</summary>
        public static string PagePath(Target t)
        {
            if (t == null) return null;
            string[] pages = new DirectoryInfo(t.Folder).GetFiles("*.png")
                .Where(f => !f.Name.StartsWith("._", StringComparison.Ordinal))
                .OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => f.FullName).ToArray();
            return t.PageIndex < pages.Length ? pages[t.PageIndex] : null;
        }

        // ImageConversion lives in UnityEngine.ImageConversionModule (netstandard 2.1), which this net48
        // project cannot reference; the game has it loaded (as KanimReloader.LoadImage does).
        private static MethodInfo encodeToPng, loadImage;

        public static byte[] EncodeToPNG(Texture2D tex)
        {
            if (encodeToPng == null)
                encodeToPng = ImageConversion().GetMethod("EncodeToPNG", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Texture2D) }, null)
                              ?? throw new MissingMethodException("UnityEngine.ImageConversion", "EncodeToPNG(Texture2D)");
            return (byte[])encodeToPng.Invoke(null, new object[] { tex });
        }

        /// <summary>Decodes <paramref name="png"/> into a new readable texture (for pixel comparisons).</summary>
        public static Texture2D Decode(byte[] png)
        {
            if (loadImage == null)
                loadImage = ImageConversion().GetMethod("LoadImage", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Texture2D), typeof(byte[]) }, null)
                            ?? throw new MissingMethodException("UnityEngine.ImageConversion", "LoadImage(Texture2D, byte[])");
            var tex = new Texture2D(2, 2);
            return (bool)loadImage.Invoke(null, new object[] { tex, png }) ? tex : null;
        }

        private static Type ImageConversion() =>
            Type.GetType("UnityEngine.ImageConversion, UnityEngine.ImageConversionModule", throwOnError: true);
    }
}
