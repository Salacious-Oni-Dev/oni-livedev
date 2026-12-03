using System;
using System.Collections;
using System.IO;
using System.Linq;
using UnityEngine;

namespace OniLiveDev
{
    /// <summary>
    /// The live check for kanim keyframe editing, opt-in with <c>--livedev-kanim-l3</c>. It needs the
    /// LiveDevTest mod's test kanim (livedev_l3test, one bank "spin" of 12 frames, two elements), so
    /// no other mod's art is touched. With a save loaded it spawns the kanim, holds frame 3 and:
    ///
    ///     the build-side readout gives each element's symbol frame pivot and UV rectangle equal to
    ///       the test kanim's build.bytes (decoded offline from the shipped file, below);
    ///   E1  moves element 0 by (+40, -20) through <see cref="KanimEdit.SetElementTransform"/>;
    ///   E2  the held frame shows it: the parsed element is the new transform, element 1 is
    ///       unchanged, and the hold is still on frame 3, paused;
    ///   E3  the saved anim.bytes differs from the original only inside that element's 24 bytes;
    ///   E4  the edit survives a reload: the saved folder parsed into a brand-new generation
    ///       still shows it;
    ///   E5  setting the original transform back restores the file byte for byte;
    ///     moves element 0's symbol frame pivot by (+8, -4) through <see cref="KanimEdit.SetSymbolFramePivot"/>;
    ///     the held frame shows it: the build readout gives the new pivot, element 1's symbol frame
    ///       and element 0's transform are unchanged, and the hold is still on frame 3, paused;
    ///     the saved build.bytes differs from the original only inside that symbol frame's 16 pivot bytes;
    ///     the pivot edit survives a fresh reload;
    ///     setting the original pivot back restores build.bytes byte for byte;
    ///   R1-R5 the same for the bank's frame rate (halved; R3: only its 4 bytes change);
    ///   F1-F5 the same for the frame order: frame 3 moves to 5, so held frame 3 shows the old frame 4
    ///       and frame 5 the old frame 3 (F2, by element 0's transform: the arm, which turns 30 degrees a frame; element 1, the base, is the same on every frame); F3: the file keeps its length
    ///       and changes only inside frames 3..5; F5: moving it back restores the file byte for byte.
    ///    the same for a symbol swap: element 0 (the arm) shows element 1's symbol frame (the base)
    ///       through <see cref="KanimEdit.SetElementSymbol"/>; only that element's first 8 bytes
    ///       (symbol hash, frame number) change; changing the arm back restores the file byte for byte.
    ///   N1-N5 a new bank: spin is copied as spin_copy through <see cref="KanimEdit.CopyBank"/>; N2 the copy
    ///       plays and holds with spin's frames; N3 the file is the old one plus spin's record renamed, appended
    ///       after the last bank, and the bank count +1; N4 survives a fresh reload; N5 holding spin again,
    ///       <see cref="KanimEdit.RemoveBank"/> restores the file byte for byte.
    ///   D1-D5 draw order: element 0 moves to 1 through <see cref="KanimEdit.MoveElement"/> (whole 60-byte
    ///       records; the game draws a frame's elements in file order); D2 the base is now element 0 and the
    ///       arm element 1, each with its own transform; D3 only frame 3's two records change.
    ///    layer: element 1's layer hash becomes "head_anim" through <see cref="KanimEdit.SetElementLayer"/>;
    ///        the held frame's hasHead turns true (the only use the parser makes of it); only its 4 bytes change.
    ///   - tint: element 0's alpha becomes 0.5 through <see cref="KanimEdit.SetElementAlpha"/> (the parser keeps
    ///       only multAlpha = r * a); only its 4 bytes change.
    ///   G1-G5 symbol flags: element 0's symbol gets FG and Bloom toggled through <see cref="KanimEdit.SetSymbolFlags"/>;
    ///       G2 the parsed symbol's flags equal it, the other symbol's are unchanged; G3 only its 4 bytes in build.bytes change.
    ///   U1-U5 duplicate frame: frame 3 is copied after itself through <see cref="KanimEdit.DuplicateFrame"/>; U2 the bank has
    ///       13 frames, frames 3 and 4 show the old frame 3 and frame 5 the old frame 4 (element 0's transform); U3 the file
    ///       is the old one with frame 3's record inserted after it and the bank's frame count +1; U5 removing frame 4 restores it.
    ///   A1-A5 add frame: an empty frame (frame 4's bounds, no elements) is inserted at 4 through <see cref="KanimEdit.AddFrame"/>;
    ///       A2 frame 4 has no elements, frames 3 and 5 show the old 3 and 4; A3 only that 20-byte record and the count change.
    ///   X1-X5 remove frame: frame 3 is removed through <see cref="KanimEdit.RemoveFrame"/>; X2 the bank has 11 frames and the
    ///       held frame 3 shows the old frame 4; X3 the file is the old one without that record, count -1;
    ///       X5 inserting the saved record back through <see cref="KanimEdit.InsertFrame"/> restores it byte for byte.
    ///
    /// A screenshot is taken while the edit shows. The last line is
    /// "RIG-VERDICT rig=KANIML3 outcome=PASS|FAIL pass=n fail=n simsec=0".
    /// </summary>
    internal sealed class KanimEditRun : MonoBehaviour
    {
        public const string Flag = "--livedev-kanim-l3";
        private const string Name = "livedev_l3test";
        private const int HeldFrame = 3;

        private int pass, fail;

        // livedev_l3test_build.bytes (testmod), decoded offline: symbol hash -> pivot (x, y, w, h)
        // and UV (x1, y1, x2, y2), each symbol's only frame.
        private static readonly (int hash, Vector4 pivot, Vector4 uv)[] BuildData =
        {
            (808844380, new Vector4(0f, 0f, 32f, 112f), new Vector4(0f, 0.25f, 0.0625f, 0.46875f)),
            (-2955855, new Vector4(0f, 0f, 128f, 128f), new Vector4(0f, 0f, 0.25f, 0.25f)),
        };

        public static void ArmIfRequested()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), Flag) < 0)
                return;
            var go = new GameObject("OniLiveDev.KanimEditRun");
            DontDestroyOnLoad(go);
            go.AddComponent<KanimEditRun>();
            LiveLog.Write("KANIML3 armed");
        }

        private void Start()
        {
            StartCoroutine(Run());
        }

        private IEnumerator Run()
        {
            while (Game.Instance == null || CameraController.Instance == null || Camera.main == null)
                yield return null;
            for (int i = 0; i < 300; i++)
                yield return null;

            string folder = KanimEdit.SourceFolder(Name);
            if (!Check(Assets.GetAnim(Name + "_kanim") != null && folder != null, $"the test kanim is loaded and its folder found ({folder})"))
            {
                Verdict();
                yield break;
            }
            string animPath = Path.Combine(folder, Name + "_anim.bytes");
            byte[] original = File.ReadAllBytes(animPath);

            Vector3 at = Camera.main.transform.position;
            at.z = Grid.GetLayerZ(Grid.SceneLayer.Front);
            KBatchedAnimController c = FXHelpers.CreateEffect(Name + "_kanim", at);
            c.Play("spin", KAnim.PlayMode.Loop);
            CameraController.Instance.SnapTo(at, 4f);
            for (int i = 0; i < 10; i++)
                yield return null;

            KanimScrub.Hold(c);
            KanimScrub.SetFrame(HeldFrame);
            yield return null;
            bool got0 = KanimEdit.TryGetElement(c, 0, out Matrix2x3 m0);
            bool got1 = KanimEdit.TryGetElement(c, 1, out Matrix2x3 m1);
            if (!Check(got0 && got1, $"frame {HeldFrame} has elements 0 and 1"))
            {
                Finish(c);
                yield break;
            }
            LiveLog.Write($"KANIML3 before e0 pos=({m0.m02:F2},{m0.m12:F2}) e1 pos=({m1.m02:F2},{m1.m12:F2})");

            int matched = 0;
            var seen = new System.Collections.Generic.List<string>();
            for (int k = 0; k < 2; k++)
            {
                if (!KanimScrub.TryGetBuildFrame(c, k, out KAnimHashedString sym, out int sf, out Vector4 p, out Vector4 u))
                {
                    seen.Add($"[{k}] none");
                    continue;
                }
                seen.Add($"[{k}] {sym.HashValue} frame {sf} pivot={p} uv=({u.x:F5},{u.y:F5},{u.z:F5},{u.w:F5})");
                foreach (var d in BuildData)
                    if (d.hash == sym.HashValue && sf == 0 && Near(p, d.pivot, 1e-3f) && Near(u, d.uv, 1e-5f))
                        matched++;
            }
            foreach (string row in KanimScrub.BuildReadout(c))
                LiveLog.Write("KANIML3 build " + row);
            Check(matched == 2, $"Build readout equals build.bytes for both elements ({matched}/2): {string.Join("; ", seen)}");

            Matrix2x3 want = m0;
            want.m02 += 40f;
            want.m12 -= 20f;
            string err = KanimEdit.SetElementTransform(c, 0, want);
            Check(err == null, "E1 edit applied" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;

            KanimEdit.TryGetElement(c, 0, out Matrix2x3 now0);
            KanimEdit.TryGetElement(c, 1, out Matrix2x3 now1);
            int shown = c.CurrentAnim != null ? c.GetCurrentFrameIndex() - c.CurrentAnim.firstFrameIdx : -1;
            Check(Same(now0, want) && Same(now1, m1) && KanimScrub.Holds(c) && KanimScrub.Frame == HeldFrame && shown == HeldFrame && c.PlayMode == KAnim.PlayMode.Paused,
                $"E2 held frame shows it: e0 pos=({now0.m02:F2},{now0.m12:F2}) want ({want.m02:F2},{want.m12:F2}), e1 same {Same(now1, m1)}, frame {shown}, hold {KanimScrub.Holds(c)}, mode {c.PlayMode}, file {c.AnimFiles?[0]?.name}");

            // The save's "mod differences" notice (Game.cs, KMod.Manager.NotifyDialog) covers the world;
            // press its OK button so the screenshot shows the edited kanim.
            var okField = typeof(ConfirmDialogScreen).GetField("confirmButton", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            int dismissed = 0;
            foreach (ConfirmDialogScreen dialog in FindObjectsOfType<ConfirmDialogScreen>())
            {
                KButton ok = (okField?.GetValue(dialog) as GameObject)?.GetComponent<KButton>();
                if (ok == null) continue;
                ok.SignalClick(KKeyCode.Mouse0);
                dismissed++;
            }
            LiveLog.Write($"KANIML3 dialogs dismissed before the screenshot: {dismissed}");
            for (int i = 0; i < 3; i++)
                yield return null;
            string shot = Path.Combine(Util.RootFolder(), "kaniml3-edited.png");
            LiveLog.Write("KANIML3 " + LiveLog.Screenshot(shot));
            for (int i = 0; i < 10; i++)
                yield return null;

            byte[] saved = File.ReadAllBytes(animPath);
            int first = -1, last = -1;
            for (int i = 0; i < Math.Min(saved.Length, original.Length); i++)
                if (saved[i] != original[i]) { if (first < 0) first = i; last = i; }
            int window = KanimEdit.ElementOffset(original, c.CurrentAnim.index - c.CurrentAnim.animFile.firstAnimIndex, HeldFrame, 0, _ => true, out _);
            Check(saved.Length == original.Length && first >= window + 32 && last < window + 56 && first >= 0,
                $"E3 file changed only in element 0's transform: bytes {first}..{last}, transform at {window + 32}..{window + 55}");

            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 again);
            Check(err == null && Same(again, want), $"E4 survives a reload: e0 pos=({again.m02:F2},{again.m12:F2})" + (err != null ? ", " + err : ""));

            err = KanimEdit.SetElementTransform(c, 0, m0);
            byte[] back = File.ReadAllBytes(animPath);
            Check(err == null && SameBytes(back, original), "E5 original transform restores the file byte for byte" + (err != null ? ": " + err : ""));

            yield return StartCoroutine(Pivots(c, folder, m0));
            yield return StartCoroutine(Retime(c, folder));
            yield return StartCoroutine(Swap(c, folder, m0));
            yield return StartCoroutine(NewBank(c, folder, m0));
            yield return StartCoroutine(Layers(c, folder, m0));
            yield return StartCoroutine(TintFlags(c, folder));
            yield return StartCoroutine(Frames(c, folder));
            Finish(c);
        }

        private IEnumerator Frames(KBatchedAnimController c, string folder)
        {
            string animPath = Path.Combine(folder, Name + "_anim.bytes");
            byte[] original = File.ReadAllBytes(animPath);
            int bank = c.CurrentAnim.index - c.CurrentAnim.animFile.firstAnimIndex;
            KanimEdit.BankLayout(original, bank, out int rateAt, out var frames, out _);
            int n = frames.Count;
            byte[] rec3 = original.Skip(frames[HeldFrame].start).Take(frames[HeldFrame].len).ToArray();
            var m = new Matrix2x3[3];
            int[] count = new int[3];

            KanimScrub.SetFrame(4);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 old4);
            KanimScrub.SetFrame(HeldFrame);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 old3);

            string err = KanimEdit.DuplicateFrame(c, HeldFrame);
            Check(err == null, "U1 duplicate frame 3 applied" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;
            bool held = Held(c);
            string state = HoldState(c);
            for (int k = 0; k < 3; k++)
            {
                KanimScrub.SetFrame(HeldFrame + k);
                yield return null;
                KanimEdit.TryGetElement(c, 0, out m[k]);
            }
            KanimScrub.SetFrame(HeldFrame);
            yield return null;
            Check(c.CurrentAnim.numFrames == n + 1 && Same(m[0], old3) && Same(m[1], old3) && Same(m[2], old4) && held,
                $"U2 {c.CurrentAnim.numFrames} frames (was {n}), frames 3/4 show the old 3 ({Same(m[0], old3)}/{Same(m[1], old3)}), frame 5 the old 4 ({Same(m[2], old4)}), {state}");
            int after3 = frames[HeldFrame].start + frames[HeldFrame].len;
            byte[] want = Splice(original, after3, 0, rec3, rateAt + 4, n + 1);
            Check(SameBytes(File.ReadAllBytes(animPath), want), $"U3 anim.bytes is the old file with frame 3's {rec3.Length}-byte record inserted at {after3} and the frame count {n} -> {n + 1}");
            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            KanimScrub.SetFrame(4);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 again4);
            KanimScrub.SetFrame(HeldFrame);
            yield return null;
            Check(err == null && c.CurrentAnim.numFrames == n + 1 && Same(again4, old3), $"U4 the duplicate survives a reload: {c.CurrentAnim.numFrames} frames" + (err != null ? ", " + err : ""));
            err = KanimEdit.RemoveFrame(c, HeldFrame + 1);
            Check(err == null && SameBytes(File.ReadAllBytes(animPath), original), "U5 removing the copy restores the file byte for byte" + (err != null ? ": " + err : ""));
            yield return null;

            err = KanimEdit.AddFrame(c, 4);
            Check(err == null, "A1 empty frame added at 4" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;
            held = Held(c);
            state = HoldState(c);
            for (int k = 0; k < 3; k++)
            {
                KanimScrub.SetFrame(HeldFrame + k);
                yield return null;
                count[k] = Elements(c);
                KanimEdit.TryGetElement(c, 0, out m[k]);
            }
            KanimScrub.SetFrame(HeldFrame);
            yield return null;
            Check(c.CurrentAnim.numFrames == n + 1 && count[1] == 0 && count[0] > 0 && Same(m[0], old3) && Same(m[2], old4) && held,
                $"A2 {c.CurrentAnim.numFrames} frames, frame 4 has {count[1]} elements, frame 3 the old 3 ({Same(m[0], old3)}), frame 5 the old 4 ({Same(m[2], old4)}), {state}");
            byte[] empty = original.Skip(frames[4].start).Take(16).Concat(BitConverter.GetBytes(0)).ToArray();
            want = Splice(original, frames[4].start, 0, empty, rateAt + 4, n + 1);
            Check(SameBytes(File.ReadAllBytes(animPath), want), $"A3 anim.bytes is the old file with a 20-byte empty frame at {frames[4].start} and the frame count {n} -> {n + 1}");
            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            KanimScrub.SetFrame(4);
            yield return null;
            int again = Elements(c);
            KanimScrub.SetFrame(HeldFrame);
            yield return null;
            Check(err == null && c.CurrentAnim.numFrames == n + 1 && again == 0, $"A4 the empty frame survives a reload: {c.CurrentAnim.numFrames} frames, frame 4 has {again} elements" + (err != null ? ", " + err : ""));
            err = KanimEdit.RemoveFrame(c, 4);
            Check(err == null && SameBytes(File.ReadAllBytes(animPath), original), "A5 removing it restores the file byte for byte" + (err != null ? ": " + err : ""));
            yield return null;

            err = KanimEdit.RemoveFrame(c, HeldFrame);
            Check(err == null, "X1 frame 3 removed" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 now3);
            Check(c.CurrentAnim.numFrames == n - 1 && Same(now3, old4) && Held(c), $"X2 {c.CurrentAnim.numFrames} frames, held frame 3 shows the old 4 ({Same(now3, old4)}), {HoldState(c)}");
            want = Splice(original, frames[HeldFrame].start, rec3.Length, new byte[0], rateAt + 4, n - 1);
            Check(SameBytes(File.ReadAllBytes(animPath), want), $"X3 anim.bytes is the old file without frame 3's record ({frames[HeldFrame].start}..{after3 - 1}) and the frame count {n} -> {n - 1}");
            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 again3);
            Check(err == null && c.CurrentAnim.numFrames == n - 1 && Same(again3, old4), $"X4 the removal survives a reload: {c.CurrentAnim.numFrames} frames" + (err != null ? ", " + err : ""));
            err = KanimEdit.InsertFrame(c, HeldFrame, rec3);
            Check(err == null && SameBytes(File.ReadAllBytes(animPath), original), "X5 inserting the saved record back restores the file byte for byte" + (err != null ? ": " + err : ""));
            yield return null;
        }

        /// <summary><paramref name="b"/> with <paramref name="cut"/> bytes at <paramref name="at"/> replaced by
        /// <paramref name="insert"/>, and the int at <paramref name="countAt"/> (before <paramref name="at"/>) set to <paramref name="count"/>.</summary>
        private static byte[] Splice(byte[] b, int at, int cut, byte[] insert, int countAt, int count)
        {
            byte[] r = b.Take(at).Concat(insert).Concat(b.Skip(at + cut)).ToArray();
            Array.Copy(BitConverter.GetBytes(count), 0, r, countAt, 4);
            return r;
        }

        private static int Elements(KBatchedAnimController c)
        {
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
            return data != null && data.TryGetFrame(c.GetCurrentFrameIndex(), out KAnim.Anim.Frame f) ? f.numElements : -1;
        }

        private IEnumerator TintFlags(KBatchedAnimController c, string folder)
        {
            string animPath = Path.Combine(folder, Name + "_anim.bytes");
            string buildPath = Path.Combine(folder, Name + "_build.bytes");
            byte[] anim0 = File.ReadAllBytes(animPath);
            byte[] build0 = File.ReadAllBytes(buildPath);
            int window = KanimEdit.ElementOffset(anim0, c.CurrentAnim.index - c.CurrentAnim.animFile.firstAnimIndex, HeldFrame, 0, _ => true, out _);

            KanimEdit.TryGetElementAlpha(c, 0, out float a0);
            float shown0 = MultAlpha(c, 0), other0 = MultAlpha(c, 1);
            string err = KanimEdit.SetElementAlpha(c, 0, 0.5f);
            Check(err == null, $"T1 alpha edit applied: element 0 alpha {a0} -> 0.5" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;
            Check(Math.Abs(MultAlpha(c, 0) - 0.5f * shown0 / a0) < 1e-4f && Math.Abs(MultAlpha(c, 1) - other0) < 1e-6f && Held(c),
                $"T2 held frame shows it: element 0 multAlpha {shown0} -> {MultAlpha(c, 0)}, element 1 same {Math.Abs(MultAlpha(c, 1) - other0) < 1e-6f}, {HoldState(c)}");
            Changed(File.ReadAllBytes(animPath), anim0, out int first, out int last, out bool sameLength);
            Check(sameLength && first >= 0 && first >= window + 16 && last < window + 20,
                $"T3 anim.bytes changed only in element 0's alpha: bytes {first}..{last}, alpha at {window + 16}..{window + 19}");
            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            Check(err == null && Math.Abs(MultAlpha(c, 0) - 0.5f * shown0 / a0) < 1e-4f, $"T4 alpha survives a reload: multAlpha {MultAlpha(c, 0)}" + (err != null ? ", " + err : ""));
            err = KanimEdit.SetElementAlpha(c, 0, a0);
            Check(err == null && SameBytes(File.ReadAllBytes(animPath), anim0), "T5 original alpha restores the file byte for byte" + (err != null ? ": " + err : ""));
            yield return null;

            KanimEdit.TryGetElementSymbol(c, 0, out int sym0, out _);
            KanimEdit.TryGetElementSymbol(c, 1, out int sym1, out _);
            KanimEdit.TryGetSymbolFlags(c, 0, out int flags0);
            int otherFlags = SymbolFlags(c, sym1);
            int want = flags0 ^ (int)(KAnim.SymbolFlags.FG | KAnim.SymbolFlags.Bloom);
            err = KanimEdit.SetSymbolFlags(c, 0, want);
            Check(err == null, $"G1 symbol flags edit applied: symbol {sym0} flags {flags0} -> {want}" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;
            Check(SymbolFlags(c, sym0) == want && SymbolFlags(c, sym1) == otherFlags && Held(c),
                $"G2 held frame's symbol shows it: flags {SymbolFlags(c, sym0)}, the other symbol same {SymbolFlags(c, sym1) == otherFlags}, {HoldState(c)}");
            int at = KanimEdit.SymbolFlagsOffset(build0, sym0, out _);
            Changed(File.ReadAllBytes(buildPath), build0, out first, out last, out sameLength);
            Check(sameLength && at >= 0 && first >= 0 && first >= at && last < at + 4,
                $"G3 build.bytes changed only in the symbol's flags: bytes {first}..{last}, flags at {at}..{at + 3}");
            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            Check(err == null && SymbolFlags(c, sym0) == want, $"G4 symbol flags survive a reload: {SymbolFlags(c, sym0)}" + (err != null ? ", " + err : ""));
            err = KanimEdit.SetSymbolFlags(c, 0, flags0);
            Check(err == null && SameBytes(File.ReadAllBytes(buildPath), build0) && SameBytes(File.ReadAllBytes(animPath), anim0),
                "G5 original flags restore build.bytes byte for byte" + (err != null ? ": " + err : ""));
        }

        private static float MultAlpha(KBatchedAnimController c, int element)
        {
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
            if (data == null || !data.TryGetFrame(c.GetCurrentFrameIndex(), out KAnim.Anim.Frame f) || element >= f.numElements)
                return float.NaN;
            return data.GetFrameElement(f.firstElementIdx + element).multAlpha;
        }

        private static int SymbolFlags(KBatchedAnimController c, int symbolHash)
        {
            KAnim.Build.Symbol s = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID)?.GetSymbol(new KAnimHashedString(symbolHash));
            return s != null ? s.flags : -1;
        }

        private IEnumerator Layers(KBatchedAnimController c, string folder, Matrix2x3 m0)
        {
            string animPath = Path.Combine(folder, Name + "_anim.bytes");
            byte[] original = File.ReadAllBytes(animPath);
            int bank = c.CurrentAnim.index - c.CurrentAnim.animFile.firstAnimIndex;
            int window = KanimEdit.ElementOffset(original, bank, HeldFrame, 0, _ => true, out _);
            KanimEdit.TryGetElementSymbol(c, 0, out int arm, out _);
            KanimEdit.TryGetElementSymbol(c, 1, out int base1, out _);
            KanimEdit.TryGetElement(c, 1, out Matrix2x3 m1);

            // Draw order: element 0 (the arm) moves behind element 1 (the base).
            string err = KanimEdit.MoveElement(c, 0, 1);
            Check(err == null, "D1 element move 0 -> 1 applied" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;
            KanimEdit.TryGetElementSymbol(c, 0, out int now0, out _);
            KanimEdit.TryGetElementSymbol(c, 1, out int now1, out _);
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 t0);
            KanimEdit.TryGetElement(c, 1, out Matrix2x3 t1);
            Check(now0 == base1 && now1 == arm && Same(t0, m1) && Same(t1, m0) && Held(c),
                $"D2 held frame draws the base first, then the arm: element 0 {now0}, element 1 {now1}, transforms moved with them {Same(t0, m1) && Same(t1, m0)}, {HoldState(c)}");
            Changed(File.ReadAllBytes(animPath), original, out int first, out int last, out bool sameLength);
            Check(sameLength && first >= 0 && first >= window && last < window + 120,
                $"D3 anim.bytes keeps its length and changed only in frame 3's two element records: bytes {first}..{last}, records at {window}..{window + 119}");
            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            KanimEdit.TryGetElementSymbol(c, 0, out int again0, out _);
            Check(err == null && again0 == base1, $"D4 draw order survives a reload: element 0 {again0}" + (err != null ? ", " + err : ""));
            err = KanimEdit.MoveElement(c, 1, 0);
            Check(err == null && SameBytes(File.ReadAllBytes(animPath), original), "D5 moving it back restores the file byte for byte" + (err != null ? ": " + err : ""));
            yield return null;

            // Layer: element 1's layer becomes "head_anim", which the parser marks as Frame.hasHead.
            int head = new KAnimHashedString("head_anim").HashValue;
            KanimEdit.TryGetElementLayer(c, 1, out int layer1);
            bool headBefore = HasHead(c);
            err = KanimEdit.SetElementLayer(c, 1, head);
            Check(err == null && layer1 != head, $"L1 layer edit applied: element 1 layer {layer1} -> {head}" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;
            KanimEdit.TryGetElementLayer(c, 1, out int nowLayer);
            KanimEdit.TryGetElementSymbol(c, 1, out int sym1, out _);
            Check(!headBefore && HasHead(c) && nowLayer == head && sym1 == base1 && Held(c),
                $"L2 held frame shows it: hasHead {headBefore} -> {HasHead(c)}, layer {nowLayer}, symbol same {sym1 == base1}, {HoldState(c)}");
            Changed(File.ReadAllBytes(animPath), original, out first, out last, out sameLength);
            Check(sameLength && first >= 0 && first >= window + 68 && last < window + 72,
                $"L3 anim.bytes changed only in element 1's layer: bytes {first}..{last}, layer at {window + 68}..{window + 71}");
            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            Check(err == null && HasHead(c), $"L4 layer survives a reload: hasHead {HasHead(c)}" + (err != null ? ", " + err : ""));
            err = KanimEdit.SetElementLayer(c, 1, layer1);
            Check(err == null && SameBytes(File.ReadAllBytes(animPath), original) && !HasHead(c), "L5 original layer restores the file byte for byte" + (err != null ? ": " + err : ""));
        }

        private static bool HasHead(KBatchedAnimController c)
        {
            KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(c.batchGroupID);
            return data != null && data.TryGetFrame(c.GetCurrentFrameIndex(), out KAnim.Anim.Frame f) && KanimStudio.FrameHasHead(f);
        }

        private IEnumerator NewBank(KBatchedAnimController c, string folder, Matrix2x3 m0)
        {
            const string Copy = "spin_copy";
            string animPath = Path.Combine(folder, Name + "_anim.bytes");
            byte[] original = File.ReadAllBytes(animPath);
            KanimEdit.BankRecords(original, out var banks, out int end, out _);
            var spin = banks.Find(r => r.name == "spin");
            float rate = c.CurrentAnim.frameRate;
            int frames = c.CurrentAnim.numFrames;
            string err = KanimEdit.CopyBank(c, Copy);
            Check(err == null && Held(c) && c.CurrentAnim.name == "spin", $"N1 bank copy applied: spin -> {Copy}, still holding {c.CurrentAnim?.name}" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;

            c.Play(Copy, KAnim.PlayMode.Loop);
            KanimScrub.Hold(c);
            KanimScrub.SetFrame(HeldFrame);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 t0);
            string shown = c.CurrentAnim?.name;
            Check(shown == Copy && c.CurrentAnim.numFrames == frames && Math.Abs(c.CurrentAnim.frameRate - rate) < 1e-4f && Same(t0, m0) && Held(c),
                $"N2 the new bank plays and holds: anim {shown}, {c.CurrentAnim?.numFrames} frames at {c.CurrentAnim?.frameRate}, frame 3 element 0 equals spin's {Same(t0, m0)}, {HoldState(c)}");

            byte[] saved = File.ReadAllBytes(animPath);
            byte[] name = System.Text.Encoding.UTF8.GetBytes(Copy);
            int oldName = 4 + BitConverter.ToInt32(original, spin.start);
            bool layout = saved.Length == original.Length + spin.len - oldName + 4 + name.Length && BitConverter.ToInt32(saved, 16) == banks.Count + 1;
            for (int i = 0; layout && i < end; i++)
                layout = i >= 16 && i < 20 || saved[i] == original[i];
            int at = end;
            layout = layout && BitConverter.ToInt32(saved, at) == name.Length;
            for (int i = 0; layout && i < name.Length; i++)
                layout = saved[at + 4 + i] == name[i];
            at += 4 + name.Length;
            for (int i = 0; layout && i < spin.len - oldName; i++)
                layout = saved[at + i] == original[spin.start + oldName + i];
            at += spin.len - oldName;
            for (int i = 0; layout && i < original.Length - end; i++)
                layout = saved[at + i] == original[end + i];
            Check(layout, $"N3 anim.bytes is the old file with spin's record appended as {Copy} after byte {end} and the bank count {banks.Count} -> {BitConverter.ToInt32(saved, 16)}: {saved.Length} bytes, was {original.Length}");

            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 again);
            Check(err == null && c.CurrentAnim?.name == Copy && Same(again, m0) && Held(c), $"N4 the new bank survives a reload: anim {c.CurrentAnim?.name}, {HoldState(c)}" + (err != null ? ", " + err : ""));

            c.Play("spin", KAnim.PlayMode.Loop);
            KanimScrub.Hold(c);
            KanimScrub.SetFrame(HeldFrame);
            yield return null;
            err = KanimEdit.RemoveBank(c, Copy);
            yield return null;
            Check(err == null && SameBytes(File.ReadAllBytes(animPath), original) && c.CurrentAnim?.name == "spin" && Held(c),
                $"N5 removing {Copy} restores the file byte for byte, {HoldState(c)}" + (err != null ? ": " + err : ""));
        }

        private IEnumerator Swap(KBatchedAnimController c, string folder, Matrix2x3 m0)
        {
            string animPath = Path.Combine(folder, Name + "_anim.bytes");
            byte[] original = File.ReadAllBytes(animPath);
            KanimEdit.TryGetElementSymbol(c, 0, out int hash0, out int frame0);
            KanimEdit.TryGetElementSymbol(c, 1, out int hash1, out int frame1);
            string err = KanimEdit.SetElementSymbol(c, 0, hash1, frame1);
            Check(err == null && hash0 != hash1, $"Selection check: symbol swap applied: element 0 {hash0}/{frame0} -> {hash1}/{frame1}" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;

            KanimEdit.TryGetElementSymbol(c, 0, out int now0, out int nowFrame0);
            KanimEdit.TryGetElementSymbol(c, 1, out int now1, out int nowFrame1);
            KanimScrub.TryGetBuildFrame(c, 0, out KAnimHashedString shownSym, out _, out _, out _);
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 t0);
            Check(now0 == hash1 && nowFrame0 == frame1 && shownSym.HashValue == hash1 && now1 == hash1 && nowFrame1 == frame1 && Same(t0, m0) && Held(c),
                $"Selection check: held frame shows it: element 0 {now0}/{nowFrame0} (build readout {shownSym.HashValue}), element 1 {now1}/{nowFrame1}, transform 0 same {Same(t0, m0)}, {HoldState(c)}");
            Changed(File.ReadAllBytes(animPath), original, out int first, out int last, out bool sameLength);
            int window = KanimEdit.ElementOffset(original, c.CurrentAnim.index - c.CurrentAnim.animFile.firstAnimIndex, HeldFrame, 0, _ => true, out _);
            Check(sameLength && first >= 0 && first >= window && last < window + 8,
                $"Selection check: anim.bytes changed only in element 0's symbol and frame: bytes {first}..{last}, ints at {window}..{window + 7}");
            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            KanimEdit.TryGetElementSymbol(c, 0, out int again0, out int againFrame0);
            Check(err == null && again0 == hash1 && againFrame0 == frame1, $"Selection check: symbol swap survives a reload: element 0 {again0}/{againFrame0}" + (err != null ? ", " + err : ""));
            err = KanimEdit.SetElementSymbol(c, 0, hash0, frame0);
            Check(err == null && SameBytes(File.ReadAllBytes(animPath), original), "Selection check: original symbol restores the file byte for byte" + (err != null ? ": " + err : ""));
        }

        private IEnumerator Pivots(KBatchedAnimController c, string folder, Matrix2x3 m0)
        {
            string buildPath = Path.Combine(folder, Name + "_build.bytes");
            byte[] original = File.ReadAllBytes(buildPath);
            KanimScrub.TryGetBuildFrame(c, 0, out KAnimHashedString sym0, out _, out _, out _);
            KanimEdit.TryGetPivot(c, 0, out Vector4 p0);
            KanimScrub.TryGetBuildFrame(c, 1, out _, out _, out Vector4 p1, out Vector4 uv1);
            Vector4 want = p0;
            want.x += 8f;
            want.y -= 4f;
            string err = KanimEdit.SetSymbolFramePivot(c, 0, want);
            Check(err == null, "P1 pivot edit applied" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;

            KanimScrub.TryGetBuildFrame(c, 0, out _, out _, out Vector4 now0, out _);
            KanimScrub.TryGetBuildFrame(c, 1, out _, out _, out Vector4 now1, out Vector4 nowUv1);
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 t0);
            int shown = c.CurrentAnim != null ? c.GetCurrentFrameIndex() - c.CurrentAnim.firstFrameIdx : -1;
            Check(Near(now0, want, 1e-3f) && Near(now1, p1, 1e-3f) && Near(nowUv1, uv1, 1e-5f) && Same(t0, m0) &&
                  KanimScrub.Holds(c) && KanimScrub.Frame == HeldFrame && shown == HeldFrame && c.PlayMode == KAnim.PlayMode.Paused,
                $"P2 held frame shows it: pivot0={now0} want {want}, element 1 same {Near(now1, p1, 1e-3f)}, transform 0 same {Same(t0, m0)}, frame {shown}, hold {KanimScrub.Holds(c)}, mode {c.PlayMode}");

            byte[] saved = File.ReadAllBytes(buildPath);
            int first = -1, last = -1;
            for (int i = 0; i < Math.Min(saved.Length, original.Length); i++)
                if (saved[i] != original[i]) { if (first < 0) first = i; last = i; }
            int at = KanimEdit.SymbolFrameOffset(original, sym0.HashValue, 0, out _);
            Check(saved.Length == original.Length && at >= 0 && first >= at + 12 && last < at + 28 && first >= 0,
                $"P3 build.bytes changed only in the pivot: bytes {first}..{last}, pivot at {at + 12}..{at + 27}");

            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            KanimScrub.TryGetBuildFrame(c, 0, out _, out _, out Vector4 again, out _);
            Check(err == null && Near(again, want, 1e-3f), $"P4 pivot survives a reload: {again}" + (err != null ? ", " + err : ""));

            err = KanimEdit.SetSymbolFramePivot(c, 0, p0);
            Check(err == null && SameBytes(File.ReadAllBytes(buildPath), original), "P5 original pivot restores build.bytes byte for byte" + (err != null ? ": " + err : ""));
        }

        private IEnumerator Retime(KBatchedAnimController c, string folder)
        {
            string animPath = Path.Combine(folder, Name + "_anim.bytes");
            byte[] original = File.ReadAllBytes(animPath);
            int bank = c.CurrentAnim.index - c.CurrentAnim.animFile.firstAnimIndex;
            KanimEdit.BankLayout(original, bank, out int rateAt, out var frames, out _);

            float rate0 = KanimEdit.GetBankRate(c);
            float want = rate0 / 2f;
            string err = KanimEdit.SetBankRate(c, want);
            Check(err == null, $"R1 rate edit applied ({rate0} -> {want})" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;
            Check(Math.Abs(c.CurrentAnim.frameRate - want) < 1e-4f && Held(c), $"R2 held anim shows it: rate {c.CurrentAnim.frameRate}, {HoldState(c)}");
            Changed(File.ReadAllBytes(animPath), original, out int first, out int last, out bool sameLength);
            Check(sameLength && first >= 0 && first >= rateAt && last < rateAt + 4, $"R3 anim.bytes changed only in the rate: bytes {first}..{last}, rate at {rateAt}..{rateAt + 3}");
            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            Check(err == null && Math.Abs(c.CurrentAnim.frameRate - want) < 1e-4f, $"R4 rate survives a reload: {c.CurrentAnim.frameRate}" + (err != null ? ", " + err : ""));
            err = KanimEdit.SetBankRate(c, rate0);
            Check(err == null && SameBytes(File.ReadAllBytes(animPath), original), "R5 original rate restores the file byte for byte" + (err != null ? ": " + err : ""));
            yield return null;

            KanimScrub.SetFrame(4);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 old4);
            KanimScrub.SetFrame(HeldFrame);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 old3);
            err = KanimEdit.MoveFrame(c, HeldFrame, 5);
            Check(err == null, "F1 frame move 3 -> 5 applied" + (err != null ? ": " + err : ""));
            for (int i = 0; i < 3; i++)
                yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 now3);
            bool held3 = Held(c);
            string state = HoldState(c);
            KanimScrub.SetFrame(5);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 now5);
            KanimScrub.SetFrame(HeldFrame);
            yield return null;
            Check(!Same(old3, old4) && Same(now3, old4) && Same(now5, old3) && held3,
                $"F2 frame 3 shows the old frame 4 ({Same(now3, old4)}) and frame 5 the old frame 3 ({Same(now5, old3)}), {state}");
            Changed(File.ReadAllBytes(animPath), original, out first, out last, out sameLength);
            int lo = frames[HeldFrame].start, hi = frames[5].start + frames[5].len;
            Check(sameLength && first >= 0 && first >= lo && last < hi, $"F3 anim.bytes keeps its length and changed only in frames 3..5: bytes {first}..{last}, frames at {lo}..{hi - 1}");
            err = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 again3);
            Check(err == null && Same(again3, old4), "F4 frame order survives a reload" + (err != null ? ": " + err : ""));
            err = KanimEdit.MoveFrame(c, 5, HeldFrame);
            Check(err == null && SameBytes(File.ReadAllBytes(animPath), original), "F5 moving it back restores the file byte for byte" + (err != null ? ": " + err : ""));
        }

        private static bool Held(KBatchedAnimController c)
        {
            int shown = c.CurrentAnim != null ? c.GetCurrentFrameIndex() - c.CurrentAnim.firstFrameIdx : -1;
            return KanimScrub.Holds(c) && KanimScrub.Frame == HeldFrame && shown == HeldFrame && c.PlayMode == KAnim.PlayMode.Paused;
        }

        private static string HoldState(KBatchedAnimController c)
        {
            int shown = c.CurrentAnim != null ? c.GetCurrentFrameIndex() - c.CurrentAnim.firstFrameIdx : -1;
            return $"frame {shown}, hold {KanimScrub.Holds(c)}, mode {c.PlayMode}";
        }

        private static void Changed(byte[] now, byte[] was, out int first, out int last, out bool sameLength)
        {
            first = last = -1;
            sameLength = now.Length == was.Length;
            for (int i = 0; i < Math.Min(now.Length, was.Length); i++)
                if (now[i] != was[i]) { if (first < 0) first = i; last = i; }
        }

        private void Finish(KBatchedAnimController c)
        {
            KanimScrub.Release();
            if (c != null)
                Util.KDestroyGameObject(c.gameObject);
            Verdict();
        }

        private static bool Same(Matrix2x3 a, Matrix2x3 b)
        {
            const float e = 1e-3f;
            return Math.Abs(a.m00 - b.m00) < e && Math.Abs(a.m01 - b.m01) < e && Math.Abs(a.m02 - b.m02) < e &&
                   Math.Abs(a.m10 - b.m10) < e && Math.Abs(a.m11 - b.m11) < e && Math.Abs(a.m12 - b.m12) < e;
        }

        private static bool Near(Vector4 a, Vector4 b, float e) =>
            Math.Abs(a.x - b.x) < e && Math.Abs(a.y - b.y) < e && Math.Abs(a.z - b.z) < e && Math.Abs(a.w - b.w) < e;

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private bool Check(bool ok, string what)
        {
            if (ok) pass++; else fail++;
            LiveLog.Write("KANIML3 " + (ok ? "PASS -- " : "FAIL -- ") + what);
            return ok;
        }

        private void Verdict()
        {
            string line = $"RIG-VERDICT rig=KANIML3 outcome={(fail == 0 && pass > 0 ? "PASS" : "FAIL")} pass={pass} fail={fail} simsec=0";
            LiveLog.Write(line);
            Debug.Log(line);
        }
    }
}
