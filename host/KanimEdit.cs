using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace OniLiveDev
{
    /// <summary>
    /// Kanim keyframe editing: set one element's transform on the frame the
    /// scrubber holds. The edit is six floats in the kanim's anim.bytes, so the file is patched
    /// in place and every other byte stays as it was: no reader/writer round trip can lose data.
    ///
    /// The edit is saved into the mod's own anim folder (the files the game loads at its next
    /// start) and then loaded as a new generation through the kanim reload path, so the screen
    /// shows exactly what the saved file holds. Only a mod's own kanims can be edited.
    /// </summary>
    public static class KanimEdit
    {
        // One element record in anim.bytes, in KGlobalAnimParser.ParseAnimData's read order:
        // symbol, frame, layer, flags (4 x int32), colour a b g r (4 x float), m1..m6, order
        // (7 x float). m1..m6 are the transform's m00, m10, m01, m11, m02, m12.
        private const int ElementSize = 60;
        private const int TransformOffset = 32;

        // One symbol frame record in build.bytes, in KGlobalAnimParser.ParseBuildData's read order:
        // sourceFrameNum, duration, buildImageIdx (3 x int32), pivot x, y, width, height, then UV
        // x1, y1, x2, y2 (8 x float).
        private const int SymbolFrameSize = 44;
        private const int PivotOffset = 12;

        private static int generation;

        /// <summary>The held frame's element <paramref name="element"/> (its readout row) gets the
        /// transform <paramref name="m"/>. Null on success, else why nothing was changed.</summary>
        public static string SetElementTransform(KBatchedAnimController c, int element, Matrix2x3 m)
        {
            if (c == null || !KanimScrub.Holds(c))
                return "hold the anim first: edits apply to the held frame";
            KAnim.Anim anim = c.CurrentAnim;
            int frame = KanimScrub.Frame;
            KAnimFile file = c.AnimFiles?.FirstOrDefault(f => f != null && f.GetData() == anim.animFile);
            if (file?.mod?.anim == null || file.mod.build == null)
                return "not a mod kanim: only a mod's own anim folder can be edited";
            string name = BaseName(file.name);
            string folder = EditFolder(name); // the project working copy first, as KanimPaint.Begin (KanimPaint)
            if (folder == null)
                return "no anim/*/" + name + "/ folder in any active mod";

            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
            byte[] bytes = (byte[])file.mod.anim.Clone();
            int at = ElementOffset(bytes, anim.index - anim.animFile.firstAnimIndex, frame, element,
                hash => data != null && data.GetSymbolIndex(new KAnimHashedString(hash)) != -1, out string why);
            if (at < 0)
                return why;
            float[] values = { m.m00, m.m10, m.m01, m.m11, m.m02, m.m12 };
            for (int i = 0; i < values.Length; i++)
                Array.Copy(BitConverter.GetBytes(values[i]), 0, bytes, at + TransformOffset + 4 * i, 4);
            return Save(c, name, folder, frame, "*_anim.bytes", bytes,
                $"anim={anim.name} frame={frame} element={element} m=({m.m00:F3},{m.m10:F3},{m.m01:F3},{m.m11:F3},{m.m02:F2},{m.m12:F2})");
        }

        /// <summary>The held frame's element <paramref name="element"/> shows frame <paramref name="frame"/>
        /// (a frame number, as the element stores it) of the symbol with hash <paramref name="symbolHash"/>
        /// instead: the element record's first two ints. The symbol must be in the build, or the game's
        /// parser would drop the element. Null on success, else why nothing was changed.</summary>
        public static string SetElementSymbol(KBatchedAnimController c, int element, int symbolHash, int frame)
        {
            if (c == null || !KanimScrub.Holds(c))
                return "hold the anim first: edits apply to the held frame";
            KAnim.Anim anim = c.CurrentAnim;
            KAnimFile file = c.AnimFiles?.FirstOrDefault(f => f != null && f.GetData() == anim.animFile);
            if (file?.mod?.anim == null || file.mod.build == null)
                return "not a mod kanim: only a mod's own anim folder can be edited";
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
            KAnim.Build.Symbol sym = data?.GetSymbol(new KAnimHashedString(symbolHash));
            if (sym?.frameLookup == null || sym.GetFrameIdx(frame) < 0)
                return $"symbol {symbolHash} frame {frame} is not in the build";
            string name = BaseName(file.name);
            string folder = EditFolder(name); // the project working copy first, as KanimPaint.Begin (KanimPaint)
            if (folder == null)
                return "no anim/*/" + name + "/ folder in any active mod";

            byte[] bytes = (byte[])file.mod.anim.Clone();
            int at = ElementOffset(bytes, anim.index - anim.animFile.firstAnimIndex, KanimScrub.Frame, element,
                hash => data.GetSymbolIndex(new KAnimHashedString(hash)) != -1, out string why);
            if (at < 0)
                return why;
            Array.Copy(BitConverter.GetBytes(symbolHash), 0, bytes, at, 4);
            Array.Copy(BitConverter.GetBytes(frame), 0, bytes, at + 4, 4);
            return Save(c, name, folder, KanimScrub.Frame, "*_anim.bytes", bytes,
                $"anim={anim.name} frame={KanimScrub.Frame} element={element} symbol={symbolHash} symbol_frame={frame}");
        }

        /// <summary>The symbol hash and frame number element <paramref name="element"/> of the shown frame
        /// stores, from the parsed kanim data (both are ints, so they equal the file's).</summary>
        public static bool TryGetElementSymbol(KBatchedAnimController c, int element, out int symbolHash, out int frame)
        {
            symbolHash = frame = 0;
            KBatchGroupData data = c != null ? KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID) : null;
            if (data == null || !data.TryGetFrame(c.GetCurrentFrameIndex(), out KAnim.Anim.Frame shown) || element < 0 || element >= shown.numElements)
                return false;
            KAnim.Anim.FrameElement e = data.GetFrameElement(shown.firstElementIdx + element);
            symbolHash = e.symbol.HashValue;
            frame = e.frame;
            return true;
        }

        /// <summary>Element <paramref name="element"/> shows frame 0 of the next symbol of its build
        /// (in build order, wrapping). Null on success.</summary>
        public static string NextSymbol(KBatchedAnimController c, int element)
        {
            if (!TryGetElementSymbol(c, element, out int hash, out _))
                return $"no element {element} on the shown frame";
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
            KAnim.Build.Symbol[] all = data.GetSymbol(new KAnimHashedString(hash))?.build?.symbols;
            if (all == null || all.Length < 2)
                return "the build has no other symbol";
            int k = Array.FindIndex(all, s => s.hash.HashValue == hash);
            return SetElementSymbol(c, element, all[(k + 1) % all.Length].hash.HashValue, 0);
        }

        /// <summary>The symbol frame that the held frame's element <paramref name="element"/> shows gets
        /// the pivot <paramref name="pivot"/> (x, y, width, height, as build.bytes stores it). Every
        /// element showing that symbol frame, on any frame, moves with it. Null on success.</summary>
        public static string SetSymbolFramePivot(KBatchedAnimController c, int element, Vector4 pivot)
        {
            string err = LocatePivot(c, element, out string name, out string folder, out byte[] bytes, out int at, out string what);
            if (err != null)
                return err;
            float[] values = { pivot.x, pivot.y, pivot.z, pivot.w };
            for (int i = 0; i < values.Length; i++)
                Array.Copy(BitConverter.GetBytes(values[i]), 0, bytes, at + PivotOffset + 4 * i, 4);
            return Save(c, name, folder, KanimScrub.Frame, "*_build.bytes", bytes,
                $"{what} pivot=({pivot.x:F2},{pivot.y:F2},{pivot.z:F2},{pivot.w:F2})");
        }

        /// <summary>The pivot of the symbol frame element <paramref name="element"/> shows, read from the
        /// kanim's build.bytes itself (the parsed bbox does not give the file's floats back bit for bit).</summary>
        public static bool TryGetPivot(KBatchedAnimController c, int element, out Vector4 pivot)
        {
            pivot = default;
            if (LocatePivot(c, element, out _, out _, out byte[] b, out int at, out _) != null)
                return false;
            at += PivotOffset;
            pivot = new Vector4(BitConverter.ToSingle(b, at), BitConverter.ToSingle(b, at + 4), BitConverter.ToSingle(b, at + 8), BitConverter.ToSingle(b, at + 12));
            return true;
        }

        /// <summary>Finds the symbol frame record of element <paramref name="element"/> of the held frame
        /// in a copy of the build.bytes. Null on success, else why.</summary>
        private static string LocatePivot(KBatchedAnimController c, int element, out string name, out string folder, out byte[] bytes, out int at, out string what)
        {
            name = folder = what = null;
            bytes = null;
            at = -1;
            if (c == null || !KanimScrub.Holds(c))
                return "hold the anim first: edits apply to the held frame";
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
            if (data == null || !data.TryGetFrame(c.GetCurrentFrameIndex(), out KAnim.Anim.Frame shown) || element < 0 || element >= shown.numElements)
                return $"no element {element} on the shown frame";
            KAnim.Anim.FrameElement e = data.GetFrameElement(shown.firstElementIdx + element);
            KAnim.Build.Symbol sym = data.GetSymbol(e.symbol);
            int idx = sym?.frameLookup != null ? sym.GetFrameIdx(e.frame) : -1;
            if (idx < 0)
                return $"element {element}'s symbol frame is not in the build";
            KAnimFile file = c.AnimFiles?.FirstOrDefault(f => f != null && f.GetData()?.build == sym.build);
            if (file?.mod?.anim == null || file.mod.build == null)
                return "not a mod kanim: only a mod's own anim folder can be edited";
            name = BaseName(file.name);
            folder = EditFolder(name); // the project working copy first, as KanimPaint.Begin (KanimPaint)
            if (folder == null)
                return "no anim/*/" + name + "/ folder in any active mod";

            bytes = (byte[])file.mod.build.Clone();
            at = SymbolFrameOffset(bytes, e.symbol.HashValue, idx - sym.firstFrameIdx, out string why);
            if (at < 0)
                return why;
            what = $"symbol={e.symbol} symbol_frame={idx - sym.firstFrameIdx}";
            return null;
        }

        /// <summary>Moves the pivot of the symbol frame element <paramref name="element"/> shows by
        /// (<paramref name="dx"/>, <paramref name="dy"/>). Null on success.</summary>
        public static string NudgePivot(KBatchedAnimController c, int element, float dx, float dy)
        {
            if (!TryGetPivot(c, element, out Vector4 p))
                return $"no symbol frame for element {element} on the shown frame";
            p.x += dx;
            p.y += dy;
            return SetSymbolFramePivot(c, element, p);
        }

        /// <summary>The held anim's bank gets the frame rate <paramref name="rate"/> (frames per second).
        /// Null on success.</summary>
        public static string SetBankRate(KBatchedAnimController c, float rate)
        {
            if (!(rate > 0f) || float.IsInfinity(rate))
                return "the frame rate must be above 0";
            string err = LocateBank(c, out string name, out string folder, out byte[] bytes, out int rateAt, out _, out string what);
            if (err != null)
                return err;
            Array.Copy(BitConverter.GetBytes(rate), 0, bytes, rateAt, 4);
            return Save(c, name, folder, KanimScrub.Frame, "*_anim.bytes", bytes, $"{what} rate={rate:F3}");
        }

        /// <summary>The held anim's bank frame rate as the kanim's anim.bytes stores it; NaN if not found.</summary>
        public static float GetBankRate(KBatchedAnimController c)
        {
            return LocateBank(c, out _, out _, out byte[] b, out int rateAt, out _, out _) == null ? BitConverter.ToSingle(b, rateAt) : float.NaN;
        }

        /// <summary>Moves frame <paramref name="from"/> of the held anim's bank to position <paramref name="to"/>
        /// (the frames between shift by one). Whole frame records move, so the file keeps its length and
        /// moving it back restores it byte for byte. The hold stays on the same frame number. Null on success.</summary>
        public static string MoveFrame(KBatchedAnimController c, int from, int to)
        {
            string err = LocateBank(c, out string name, out string folder, out byte[] bytes, out _, out List<(int start, int len)> frames, out string what);
            if (err != null)
                return err;
            if (from < 0 || from >= frames.Count || to < 0 || to >= frames.Count)
                return $"frames {from} and {to} must both be in 0..{frames.Count - 1}";
            if (from == to)
                return null;
            var records = frames.Select(f => bytes.Skip(f.start).Take(f.len).ToArray()).ToList();
            byte[] moved = records[from];
            records.RemoveAt(from);
            records.Insert(to, moved);
            int at = frames[0].start;
            foreach (byte[] r in records)
            {
                Array.Copy(r, 0, bytes, at, r.Length);
                at += r.Length;
            }
            return Save(c, name, folder, KanimScrub.Frame, "*_anim.bytes", bytes, $"{what} move_frame={from}->{to}");
        }

        /// <summary>Inserts a copy of frame <paramref name="frame"/> of the held anim's bank right after it
        /// (the bank's frame count goes up by one). Removing the copy restores the file byte for byte. Null on success.</summary>
        public static string DuplicateFrame(KBatchedAnimController c, int frame)
        {
            string err = LocateBank(c, out _, out _, out byte[] bytes, out _, out List<(int start, int len)> frames, out _);
            if (err != null)
                return err;
            if (frame < 0 || frame >= frames.Count)
                return $"frame {frame} must be in 0..{frames.Count - 1}";
            return InsertFrame(c, frame + 1, bytes.Skip(frames[frame].start).Take(frames[frame].len).ToArray());
        }

        /// <summary>Inserts an empty frame (no elements, frame <paramref name="at"/>'s bounds, or the last
        /// frame's when appending) at position <paramref name="at"/> of the held anim's bank. Null on success.</summary>
        public static string AddFrame(KBatchedAnimController c, int at)
        {
            string err = LocateBank(c, out _, out _, out byte[] bytes, out _, out List<(int start, int len)> frames, out _);
            if (err != null)
                return err;
            if (at < 0 || at > frames.Count)
                return $"position {at} must be in 0..{frames.Count}";
            int bounds = frames[Math.Min(at, frames.Count - 1)].start;
            return InsertFrame(c, at, bytes.Skip(bounds).Take(16).Concat(BitConverter.GetBytes(0)).ToArray());
        }

        /// <summary>Inserts <paramref name="record"/> (frame bounds, element count, elements, as
        /// KGlobalAnimParser.ParseAnimData reads one frame) at position <paramref name="at"/> of the held
        /// anim's bank and adds one to the bank's frame count. Null on success.</summary>
        public static string InsertFrame(KBatchedAnimController c, int at, byte[] record)
        {
            string err = LocateBank(c, out string name, out string folder, out byte[] bytes, out int rateAt, out List<(int start, int len)> frames, out string what);
            if (err != null)
                return err;
            if (at < 0 || at > frames.Count)
                return $"position {at} must be in 0..{frames.Count}";
            if (record == null || record.Length < 20 || record.Length != 20 + ElementSize * BitConverter.ToInt32(record, 16))
                return "not a frame record";
            int where = at < frames.Count ? frames[at].start : frames[frames.Count - 1].start + frames[frames.Count - 1].len;
            byte[] patched = bytes.Take(where).Concat(record).Concat(bytes.Skip(where)).ToArray();
            Array.Copy(BitConverter.GetBytes(frames.Count + 1), 0, patched, rateAt + 4, 4);
            return Save(c, name, folder, KanimScrub.Frame, "*_anim.bytes", patched, $"{what} insert_frame={at}");
        }

        /// <summary>Removes frame <paramref name="frame"/> of the held anim's bank (the bank's frame count goes
        /// down by one; a bank keeps at least one frame). The hold moves back one frame if it was on the last.
        /// Null on success.</summary>
        public static string RemoveFrame(KBatchedAnimController c, int frame)
        {
            string err = LocateBank(c, out string name, out string folder, out byte[] bytes, out int rateAt, out List<(int start, int len)> frames, out string what);
            if (err != null)
                return err;
            if (frame < 0 || frame >= frames.Count)
                return $"frame {frame} must be in 0..{frames.Count - 1}";
            if (frames.Count < 2)
                return "a bank keeps at least one frame";
            byte[] patched = bytes.Take(frames[frame].start).Concat(bytes.Skip(frames[frame].start + frames[frame].len)).ToArray();
            Array.Copy(BitConverter.GetBytes(frames.Count - 1), 0, patched, rateAt + 4, 4);
            return Save(c, name, folder, Math.Min(KanimScrub.Frame, frames.Count - 2), "*_anim.bytes", patched, $"{what} remove_frame={frame}");
        }

        /// <summary>The held frame's element <paramref name="element"/> gets the layer (folder) hash
        /// <paramref name="layerHash"/>: the element record's third int. The game reads it only to mark a
        /// frame that has a "head_anim" layer (KGlobalAnimParser.ParseAnimData sets Frame.hasHead). Null on success.</summary>
        public static string SetElementLayer(KBatchedAnimController c, int element, int layerHash)
        {
            string err = LocateElement(c, element, out string name, out string folder, out byte[] bytes, out int at);
            if (err != null)
                return err;
            Array.Copy(BitConverter.GetBytes(layerHash), 0, bytes, at + 8, 4);
            return Save(c, name, folder, KanimScrub.Frame, "*_anim.bytes", bytes,
                $"anim={c.CurrentAnim.name} frame={KanimScrub.Frame} element={element} layer={layerHash}");
        }

        /// <summary>The held frame's element <paramref name="element"/> gets the alpha <paramref name="alpha"/>: the
        /// first colour float of its record (a, b, g, r). ParseAnimData keeps only multAlpha = r * a and asserts
        /// r = g = b, so alpha is the one colour value the game shows. Null on success.</summary>
        public static string SetElementAlpha(KBatchedAnimController c, int element, float alpha)
        {
            if (!(alpha >= 0f && alpha <= 1f))
                return "alpha must be in 0..1";
            string err = LocateElement(c, element, out string name, out string folder, out byte[] bytes, out int at);
            if (err != null)
                return err;
            Array.Copy(BitConverter.GetBytes(alpha), 0, bytes, at + 16, 4);
            return Save(c, name, folder, KanimScrub.Frame, "*_anim.bytes", bytes,
                $"anim={c.CurrentAnim.name} frame={KanimScrub.Frame} element={element} alpha={alpha:F3}");
        }

        /// <summary>The alpha float of the held frame's element <paramref name="element"/>, from anim.bytes.</summary>
        public static bool TryGetElementAlpha(KBatchedAnimController c, int element, out float alpha)
        {
            alpha = 0f;
            if (LocateElement(c, element, out _, out _, out byte[] b, out int at) != null)
                return false;
            alpha = BitConverter.ToSingle(b, at + 16);
            return true;
        }

        /// <summary>The symbol that the held frame's element <paramref name="element"/> shows gets the flags
        /// <paramref name="flags"/> (KAnim.SymbolFlags: Bloom, OnLight, SnapTo, FG, SH), the int after its
        /// colour channel in build.bytes. Every element showing that symbol gets them. Null on success.</summary>
        public static string SetSymbolFlags(KBatchedAnimController c, int element, int flags)
        {
            string err = LocateSymbolFlags(c, element, out string name, out string folder, out byte[] bytes, out int at, out int hash);
            if (err != null)
                return err;
            Array.Copy(BitConverter.GetBytes(flags), 0, bytes, at, 4);
            return Save(c, name, folder, KanimScrub.Frame, "*_build.bytes", bytes, $"symbol={hash} flags={flags}");
        }

        /// <summary>bit <paramref name="bit"/> of the symbol flags set (<paramref name="on"/>) or
        /// cleared on the symbol of every element in <paramref name="elements"/> of the held frame, in one build.bytes
        /// write (SetSymbolFlags writes and reloads once per call). Elements of another kanim file are skipped. Null on
        /// success.</summary>
        public static string SetSymbolFlagBit(KBatchedAnimController c, List<int> elements, int bit, bool on)
        {
            if (elements == null || elements.Count == 0) return "no layers selected";
            string err = LocateSymbolFlags(c, elements[0], out string name, out string folder, out byte[] bytes, out _, out _);
            if (err != null) return err;
            int done = 0, skipped = 0;
            for (int i = 0; i < elements.Count; i++)
            {
                if (!TryGetElementSymbol(c, elements[i], out int hash, out _)) { skipped++; continue; }
                int at = SymbolFlagsOffset(bytes, hash, out _);
                if (at < 0) { skipped++; continue; }
                int flags = BitConverter.ToInt32(bytes, at);
                int now = on ? flags | bit : flags & ~bit;
                Array.Copy(BitConverter.GetBytes(now), 0, bytes, at, 4);
                done++;
            }
            if (done == 0) return "no selected layer's symbol is in " + name;
            string r = Save(c, name, folder, KanimScrub.Frame, "*_build.bytes", bytes, $"flag bit {bit} {(on ? "on" : "off")} on {done} layer(s)");
            if (r == null && skipped > 0) LiveLog.Write($"studio flags: bit {bit} skipped {skipped} layer(s) of another kanim");
            return r;
        }

        /// <summary>The flags of the symbol element <paramref name="element"/> shows, from build.bytes.</summary>
        public static bool TryGetSymbolFlags(KBatchedAnimController c, int element, out int flags)
        {
            flags = 0;
            if (LocateSymbolFlags(c, element, out _, out _, out byte[] b, out int at, out _) != null)
                return false;
            flags = BitConverter.ToInt32(b, at);
            return true;
        }

        private static string LocateSymbolFlags(KBatchedAnimController c, int element, out string name, out string folder, out byte[] bytes, out int at, out int hash)
        {
            name = folder = null;
            bytes = null;
            at = -1;
            hash = 0;
            if (c == null || !KanimScrub.Holds(c))
                return "hold the anim first: edits apply to the held frame";
            if (!TryGetElementSymbol(c, element, out hash, out _))
                return $"no element {element} on the shown frame";
            int symbolHash = hash;
            KAnim.Build.Symbol sym = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID).GetSymbol(new KAnimHashedString(symbolHash));
            KAnimFile file = c.AnimFiles?.FirstOrDefault(f => f != null && f.GetData()?.build == sym?.build);
            if (file?.mod?.anim == null || file.mod.build == null)
                return "not a mod kanim: only a mod's own anim folder can be edited";
            name = BaseName(file.name);
            folder = EditFolder(name); // the project working copy first, as KanimPaint.Begin (KanimPaint)
            if (folder == null)
                return "no anim/*/" + name + "/ folder in any active mod";
            bytes = (byte[])file.mod.build.Clone();
            at = SymbolFlagsOffset(bytes, symbolHash, out string why);
            return at < 0 ? why : null;
        }

        /// <summary>The byte offset of the flags int of the symbol with hash <paramref name="symbolHash"/> in
        /// build.bytes (version 9 or 10), in ParseBuildData's order, or -1 with the reason.</summary>
        public static int SymbolFlagsOffset(byte[] b, int symbolHash, out string why)
        {
            int frame0 = SymbolFrameOffset(b, symbolHash, 0, out why);
            // A symbol's header ends with colour channel, flags, numFrames; its first frame record follows.
            return frame0 < 0 ? -1 : frame0 - 8;
        }

        /// <summary>The layer hash of the held frame's element <paramref name="element"/>, from the kanim's
        /// anim.bytes (the parsed data does not keep it).</summary>
        public static bool TryGetElementLayer(KBatchedAnimController c, int element, out int layerHash)
        {
            layerHash = 0;
            if (LocateElement(c, element, out _, out _, out byte[] b, out int at) != null)
                return false;
            layerHash = BitConverter.ToInt32(b, at + 8);
            return true;
        }

        /// <summary>Moves element <paramref name="from"/> of the held frame to position <paramref name="to"/>
        /// (the elements between shift by one). The game draws a frame's elements in their file order
        /// (ParseAnimData adds them to frameElements as read; the record's own order float is read and
        /// dropped), so this is the draw order. Whole records move, so the file keeps its length. Null on success.</summary>
        public static string MoveElement(KBatchedAnimController c, int from, int to)
        {
            string err = LocateElement(c, from, out string name, out string folder, out byte[] bytes, out int fromAt);
            if (err != null)
                return err;
            if (from == to)
                return null;
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
            int toAt = ElementOffset(bytes, c.CurrentAnim.index - c.CurrentAnim.animFile.firstAnimIndex, KanimScrub.Frame, to,
                hash => data.GetSymbolIndex(new KAnimHashedString(hash)) != -1, out string why);
            if (toAt < 0)
                return why;
            int lo = Math.Min(fromAt, toAt), hi = Math.Max(fromAt, toAt) + ElementSize;
            var records = new List<byte[]>();
            for (int i = lo; i < hi; i += ElementSize)
                records.Add(bytes.Skip(i).Take(ElementSize).ToArray());
            int f = (fromAt - lo) / ElementSize, t = (toAt - lo) / ElementSize;
            byte[] moved = records[f];
            records.RemoveAt(f);
            records.Insert(t, moved);
            for (int k = 0; k < records.Count; k++)
                Array.Copy(records[k], 0, bytes, lo + k * ElementSize, ElementSize);
            return Save(c, name, folder, KanimScrub.Frame, "*_anim.bytes", bytes,
                $"anim={c.CurrentAnim.name} frame={KanimScrub.Frame} move_element={from}->{to}");
        }

        /// <summary>Element <paramref name="element"/> of the held frame in a copy of the kanim's anim.bytes.
        /// Null on success, else why.</summary>
        private static string LocateElement(KBatchedAnimController c, int element, out string name, out string folder, out byte[] bytes, out int at)
        {
            at = -1;
            string err = LocateFile(c, out name, out folder, out bytes);
            if (err != null)
                return err;
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
            at = ElementOffset(bytes, c.CurrentAnim.index - c.CurrentAnim.animFile.firstAnimIndex, KanimScrub.Frame, element,
                hash => data != null && data.GetSymbolIndex(new KAnimHashedString(hash)) != -1, out string why);
            return at < 0 ? why : null;
        }

        /// <summary>Appends a copy of the held anim's bank named <paramref name="newName"/> after the last bank
        /// (the bank count at byte 16 goes up by one; the bank record is the same bytes with the new name).
        /// The hold stays on the held anim. Null on success.</summary>
        public static string CopyBank(KBatchedAnimController c, string newName)
        {
            string err = LocateFile(c, out string name, out string folder, out byte[] bytes);
            if (err != null)
                return err;
            if (string.IsNullOrEmpty(newName))
                return "the new bank needs a name";
            if (!BankRecords(bytes, out var banks, out int end, out string why))
                return why;
            if (banks.Any(r => r.name == newName))
                return $"a bank named {newName} is already in the file";
            var held = banks.FirstOrDefault(r => r.name == c.CurrentAnim.name);
            if (held.name == null)
                return $"bank {c.CurrentAnim.name} not in anim.bytes";
            byte[] nameBytes = Encoding.UTF8.GetBytes(newName);
            int oldNameLen = 4 + BitConverter.ToInt32(bytes, held.start);
            var copy = new List<byte>();
            copy.AddRange(BitConverter.GetBytes(nameBytes.Length));
            copy.AddRange(nameBytes);
            copy.AddRange(bytes.Skip(held.start + oldNameLen).Take(held.len - oldNameLen));
            byte[] patched = bytes.Take(end).Concat(copy).Concat(bytes.Skip(end)).ToArray();
            Array.Copy(BitConverter.GetBytes(banks.Count + 1), 0, patched, 16, 4);
            return Save(c, name, folder, KanimScrub.Frame, "*_anim.bytes", patched, $"copy_bank={held.name}->{newName}");
        }

        /// <summary>Removes the bank named <paramref name="bankName"/> (the bank count at byte 16 goes down by
        /// one). The held anim's own bank cannot be removed. Null on success.</summary>
        public static string RemoveBank(KBatchedAnimController c, string bankName)
        {
            string err = LocateFile(c, out string name, out string folder, out byte[] bytes);
            if (err != null)
                return err;
            if (bankName == c.CurrentAnim.name)
                return "the held anim's own bank cannot be removed: hold another anim first";
            if (!BankRecords(bytes, out var banks, out _, out string why))
                return why;
            var gone = banks.FirstOrDefault(r => r.name == bankName);
            if (gone.name == null)
                return $"no bank named {bankName} in anim.bytes";
            if (banks.Count < 2)
                return "the file's last bank cannot be removed";
            byte[] patched = bytes.Take(gone.start).Concat(bytes.Skip(gone.start + gone.len)).ToArray();
            Array.Copy(BitConverter.GetBytes(banks.Count - 1), 0, patched, 16, 4);
            return Save(c, name, folder, KanimScrub.Frame, "*_anim.bytes", patched, $"remove_bank={bankName}");
        }

        /// <summary>A copy of the held anim's kanim's anim.bytes and its folder. Null on success, else why.</summary>
        private static string LocateFile(KBatchedAnimController c, out string name, out string folder, out byte[] bytes)
        {
            name = folder = null;
            bytes = null;
            if (c == null || !KanimScrub.Holds(c))
                return "hold the anim first: edits apply to the held frame";
            KAnim.Anim anim = c.CurrentAnim;
            KAnimFile file = c.AnimFiles?.FirstOrDefault(f => f != null && f.GetData() == anim.animFile);
            if (file?.mod?.anim == null || file.mod.build == null)
                return "not a mod kanim: only a mod's own anim folder can be edited";
            name = BaseName(file.name);
            folder = EditFolder(name); // the project working copy first, as KanimPaint.Begin (KanimPaint)
            if (folder == null)
                return "no anim/*/" + name + "/ folder in any active mod";
            bytes = (byte[])file.mod.anim.Clone();
            return null;
        }

        /// <summary>Every bank record of anim.bytes (version 5) as name, start and length, in
        /// KGlobalAnimParser.ParseAnimData's order, and <paramref name="end"/>: where the last one ends
        /// (the maxVisSymbolFrames int and the hash table follow).</summary>
        public static bool BankRecords(byte[] b, out List<(string name, int start, int len)> banks, out int end, out string why)
        {
            banks = new List<(string name, int start, int len)>();
            end = -1;
            why = null;
            if (b.Length < 20 || Encoding.ASCII.GetString(b, 0, 4) != "ANIM" || BitConverter.ToUInt32(b, 4) != 5)
            {
                why = "anim.bytes is not version 5";
                return false;
            }
            int i = 16;
            int anims = BitConverter.ToInt32(b, i); i += 4;
            for (int a = 0; a < anims; a++)
            {
                int start = i;
                int len = BitConverter.ToInt32(b, i); i += 4;
                string bank = Encoding.UTF8.GetString(b, i, Math.Max(0, len)); i += Math.Max(0, len);
                i += 8; // root symbol hash, frame rate
                int count = BitConverter.ToInt32(b, i); i += 4;
                for (int f = 0; f < count; f++)
                {
                    i += 16; // frame bounds x, y, w, h
                    int elements = BitConverter.ToInt32(b, i); i += 4 + ElementSize * elements;
                }
                banks.Add((bank, start, i - start));
            }
            end = i;
            return true;
        }

        /// <summary>The held anim's bank in a copy of the kanim's anim.bytes: where its rate float is and
        /// where each frame record starts and ends. Null on success, else why.</summary>
        private static string LocateBank(KBatchedAnimController c, out string name, out string folder, out byte[] bytes, out int rateAt, out List<(int start, int len)> frames, out string what)
        {
            name = folder = what = null;
            bytes = null;
            rateAt = -1;
            frames = null;
            if (c == null || !KanimScrub.Holds(c))
                return "hold the anim first: edits apply to the held frame";
            KAnim.Anim anim = c.CurrentAnim;
            KAnimFile file = c.AnimFiles?.FirstOrDefault(f => f != null && f.GetData() == anim.animFile);
            if (file?.mod?.anim == null || file.mod.build == null)
                return "not a mod kanim: only a mod's own anim folder can be edited";
            name = BaseName(file.name);
            folder = EditFolder(name); // the project working copy first, as KanimPaint.Begin (KanimPaint)
            if (folder == null)
                return "no anim/*/" + name + "/ folder in any active mod";
            bytes = (byte[])file.mod.anim.Clone();
            int bank = anim.index - anim.animFile.firstAnimIndex;
            if (!BankLayout(bytes, bank, out rateAt, out frames, out string why))
                return why;
            what = $"anim={anim.name} bank={bank}";
            return null;
        }

        /// <summary>The layout of bank <paramref name="bank"/> in anim.bytes (version 5), read in
        /// KGlobalAnimParser.ParseAnimData's order: the rate float's offset and each frame record (bounds,
        /// element count, elements) as start and length.</summary>
        public static bool BankLayout(byte[] b, int bank, out int rateAt, out List<(int start, int len)> frames, out string why)
        {
            rateAt = -1;
            frames = new List<(int start, int len)>();
            why = null;
            if (b.Length < 20 || Encoding.ASCII.GetString(b, 0, 4) != "ANIM" || BitConverter.ToUInt32(b, 4) != 5)
            {
                why = "anim.bytes is not version 5";
                return false;
            }
            int i = 16;
            int anims = BitConverter.ToInt32(b, i); i += 4;
            if (bank < 0 || bank >= anims)
            {
                why = $"bank {bank} not in file ({anims} banks)";
                return false;
            }
            for (int a = 0; a <= bank; a++)
            {
                int len = BitConverter.ToInt32(b, i); i += 4 + Math.Max(0, len);
                i += 4; // root symbol hash
                if (a == bank) rateAt = i;
                i += 4; // frame rate
                int count = BitConverter.ToInt32(b, i); i += 4;
                for (int f = 0; f < count; f++)
                {
                    int start = i;
                    i += 16; // frame bounds x, y, w, h
                    int elements = BitConverter.ToInt32(b, i); i += 4 + ElementSize * elements;
                    if (a == bank) frames.Add((start, i - start));
                }
            }
            return true;
        }

        /// <summary>Writes <paramref name="bytes"/> over the folder's one file matching
        /// <paramref name="pattern"/> (temp file, then copy) and reloads the folder.</summary>
        private static string Save(KBatchedAnimController c, string name, string folder, int frame, string pattern, byte[] bytes, string what)
        {
            // kanim2: a kanim held by a kanim2 file saves into its text (Kanim2Save), not into .bytes files.
            string result;
            if (Kanim2Save.Holds(name, folder))
            {
                result = Kanim2Save.Save(c, name, frame, pattern == "*_anim.bytes", bytes, what);
                return result == null ? KanimStudio.AfterInspectorSave(name) : result;
            }
            string path = Directory.GetFiles(folder, pattern).FirstOrDefault();
            if (path == null)
                return "no " + pattern + " in " + folder;
            string tmp = path + ".tmp";
            KanimBackup.Before(path);
            File.WriteAllBytes(tmp, bytes);
            File.Copy(tmp, path, overwrite: true);
            File.Delete(tmp);
            LiveLog.Write($"LIVEDEV-KANIM-EDIT name={name} {what} saved={path}");
            result = ReloadFromFolder(c, name, folder, frame);
            return result == null ? KanimStudio.AfterInspectorSave(name) : result;
        }

        /// <summary>The byte offset of frame <paramref name="frameInSymbol"/> of the symbol with hash
        /// <paramref name="symbolHash"/> in build.bytes (version 9 or 10), or -1 with the reason.</summary>
        public static int SymbolFrameOffset(byte[] b, int symbolHash, int frameInSymbol, out string why)
        {
            why = null;
            int version = b.Length >= 16 && Encoding.ASCII.GetString(b, 0, 4) == "BILD" ? BitConverter.ToInt32(b, 4) : -1;
            if (version != 9 && version != 10)
            {
                why = "build.bytes is not version 9 or 10";
                return -1;
            }
            int symbols = BitConverter.ToInt32(b, 8);
            int i = 16;
            int len = BitConverter.ToInt32(b, i); i += 4 + Math.Max(0, len);
            for (int s = 0; s < symbols; s++)
            {
                int hash = BitConverter.ToInt32(b, i); i += 4;
                if (version > 9) i += 4; // path
                i += 8; // colour channel, flags
                int frames = BitConverter.ToInt32(b, i); i += 4;
                if (hash == symbolHash)
                {
                    if (frameInSymbol < 0 || frameInSymbol >= frames)
                    {
                        why = $"symbol frame {frameInSymbol} not in symbol ({frames} frames)";
                        return -1;
                    }
                    return i + SymbolFrameSize * frameInSymbol;
                }
                i += SymbolFrameSize * frames;
            }
            why = $"symbol {symbolHash} not in build.bytes";
            return -1;
        }

        /// <summary>Moves the held frame's element by (<paramref name="dx"/>, <paramref name="dy"/>) in kanim
        /// units. Null on success.</summary>
        public static string Nudge(KBatchedAnimController c, int element, float dx, float dy)
        {
            if (!TryGetElement(c, element, out Matrix2x3 m))
                return $"no element {element} on the shown frame";
            m.m02 += dx;
            m.m12 += dy;
            return SetElementTransform(c, element, m);
        }

        /// <summary>The transform of element <paramref name="element"/> (a readout row) of the frame the
        /// controller shows, from the parsed kanim data.</summary>
        public static bool TryGetElement(KBatchedAnimController c, int element, out Matrix2x3 m)
        {
            m = default;
            KBatchGroupData data = c != null ? KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID) : null;
            if (data == null || !data.TryGetFrame(c.GetCurrentFrameIndex(), out KAnim.Anim.Frame frame))
                return false;
            if (element < 0 || element >= frame.numElements)
                return false;
            m = data.GetFrameElement(frame.firstElementIdx + element).transform;
            return true;
        }

        /// <summary>Loads the mod's saved files as a new generation (the kanim reload path), then
        /// keeps the hold on the same frame of the swapped anim. <paramref name="fresh"/> parses the
        /// files into a new generation even when they equal the active one. Null on success.</summary>
        public static string ReloadFromFolder(KBatchedAnimController c, string name, string folder, int frame, bool fresh = false)
        {
            string gen = "edit" + (++generation);
            string staged = KanimReloader.StageDir(name, gen);
            Directory.CreateDirectory(staged);
            foreach (string f in Directory.GetFiles(folder))
                if (f.EndsWith(".png", StringComparison.Ordinal) || f.EndsWith(".bytes", StringComparison.Ordinal))
                    File.Copy(f, Path.Combine(staged, Path.GetFileName(f)), overwrite: true);
            string verdict = KanimReloader.Reload(name, gen, fresh).Text;
            if (verdict.IndexOf("\"ok\":true", StringComparison.Ordinal) < 0)
                return "reload refused: " + verdict;
            KanimScrub.Rebind(c, frame);
            return null;
        }

        /// <summary>The byte offset of the element record, or -1 with the reason. Elements whose
        /// symbol the build lacks are skipped, as the game's parser skips them, so
        /// <paramref name="element"/> counts the same rows the readout shows.</summary>
        public static int ElementOffset(byte[] b, int anim, int frame, int element, Func<int, bool> present, out string why)
        {
            why = null;
            int i = 0;
            if (b.Length < 20 || Encoding.ASCII.GetString(b, 0, 4) != "ANIM" || BitConverter.ToUInt32(b, 4) != 5)
            {
                why = "anim.bytes is not version 5";
                return -1;
            }
            i = 16;
            int anims = BitConverter.ToInt32(b, i); i += 4;
            if (anim < 0 || anim >= anims)
            {
                why = $"bank {anim} not in file ({anims} banks)";
                return -1;
            }
            for (int a = 0; a < anims; a++)
            {
                int len = BitConverter.ToInt32(b, i); i += 4 + Math.Max(0, len);
                i += 8; // root symbol hash, frame rate
                int frames = BitConverter.ToInt32(b, i); i += 4;
                for (int f = 0; f < frames; f++)
                {
                    i += 16; // frame bounds x, y, w, h
                    int elements = BitConverter.ToInt32(b, i); i += 4;
                    int shown = 0;
                    for (int e = 0; e < elements; e++, i += ElementSize)
                    {
                        if (a != anim || f != frame)
                            continue;
                        if (!present(BitConverter.ToInt32(b, i)))
                            continue;
                        if (shown++ == element)
                            return i;
                    }
                    if (a == anim && f == frame)
                    {
                        why = $"element {element} not on frame {frame} ({shown} shown)";
                        return -1;
                    }
                }
            }
            why = $"frame {frame} not in bank {anim}";
            return -1;
        }

        /// <summary>Where an edit of kanim <paramref name="name"/> saves: the folder of the kanim2 file holding it (kanim2
        /// Kanim2Save), else KanimStudio.Locate (the project working copy, then the mod's anim folder).</summary>
        private static string EditFolder(string name) => Kanim2Save.FolderOf(name) ?? KanimStudio.Locate(name);

        /// <summary>"name_kanim" or a reload generation's "name_kanim_ld3" -> "name". The LAST "_kanim": a kanim
        /// whose own name holds "_kanim" (the studio's default "new_kanim" is the file "new_kanim_kanim") keeps it.</summary>
        public static string BaseName(string fileName)
        {
            int k = fileName.LastIndexOf("_kanim", StringComparison.Ordinal);
            return k > 0 ? fileName.Substring(0, k) : fileName;
        }

        /// <summary>anim/&lt;group&gt;/&lt;name&gt;/ of the active mod that holds it, as KMod.Mod.LoadAnimation
        /// lays a mod's kanims out; null if none does.</summary>
        public static string SourceFolder(string name)
        {
            foreach (KMod.Mod mod in Global.Instance.modManager.mods)
            {
                if (!mod.IsActive())
                    continue;
                string anim = Path.Combine(mod.ContentPath, "anim");
                if (!Directory.Exists(anim))
                    continue;
                foreach (string group in Directory.GetDirectories(anim))
                {
                    string dir = Path.Combine(group, name);
                    if (Directory.Exists(dir))
                        return dir;
                }
            }
            return null;
        }
    }
}
