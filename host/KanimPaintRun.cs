using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using UnityEngine;

namespace OniLiveDev
{
    /// <summary>
    /// The live check for in-game painting, opt-in with <c>--livedev-kanim-l4</c>. It uses the
    /// LiveDevTest mod's test kanim (livedev_l3test), so no other mod's art
    /// is touched. With a save loaded it spawns the kanim, holds frame 3, targets element 0 (the arm,
    /// turned 90 degrees on that frame) and:
    ///
    ///     the target is the arm's symbol frame: its page rectangle is the build's UVs (file terms
    ///       (0, 0.25)-(0.0625, 0.46875), y flipped as KGlobalAnimParser.ParseBuildData stores it) times the page size;
    ///     a 3-texel line painted through <see cref="KanimPaint.TexelToWorld"/> and <see cref="KanimPaint.Stroke"/>
    ///       (world points, the path a mouse stroke takes) lands on exactly those texels of the page;
    ///     the live page texture holds it at mip 0, and mips 1 and 2 changed (Apply regenerated them);
    ///     every texel outside the rectangle is unchanged;
    ///     undo gives back the original page, and redo puts the line back;
    ///     save writes the PNG (decoded, it equals the painted page), and a fresh reload (a new
    ///       generation, new texture objects) targeted again shows the line;
    ///     undo, then save, restores the PNG's decoded pixels exactly;
    ///   F0-F4 fill: a line splits the arm's orange; a contiguous fill takes only the 250 texels below it,
    ///       a global fill the 240 above, a tolerance-255 fill the whole rectangle and nothing outside; 4 undos restore it;
    ///    picker: raw texels inside the rectangle, none outside, the painted texel then the undone one, no change;
    ///   C1-C4 palette: page colours most used first, .gpl and .hex imports, a bad line refused with its number.
    ///
    /// For the screenshot check, a size-8 square is painted inside the rectangle's top-left texel corner for a
    /// screenshot (kaniml4-painted.png) and undone: which end of the arm it shows on is the playtest
    /// verdict on the bbox-to-UV corner pairing, which this check's round trip cannot see.
    /// The last line is "RIG-VERDICT rig=KANIML4 outcome=PASS|FAIL pass=n fail=n simsec=0".
    /// </summary>
    internal sealed class KanimPaintRun : MonoBehaviour
    {
        public const string Flag = "--livedev-kanim-l4";
        private const string Name = "livedev_l3test";
        private const int HeldFrame = 3;
        private const int ArmHash = 808844380;
        private static readonly Vector4 ArmUv = new Vector4(0f, 0.25f, 0.0625f, 0.46875f); // file terms, livedev_l3test_build.bytes
        private static readonly Color32 Ink = new Color32(255, 0, 255, 255);

        private int pass, fail;

        public static void ArmIfRequested()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), Flag) < 0)
                return;
            var go = new GameObject("OniLiveDev.KanimPaintRun");
            DontDestroyOnLoad(go);
            go.AddComponent<KanimPaintRun>();
            LiveLog.Write("KANIML4 armed");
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

            string err = KanimPaint.Begin(c, 0);
            KanimPaint.Target t = KanimPaint.Current;
            if (!Check(err == null && t != null, "P0 element 0 targeted" + (err != null ? ": " + err : "")))
            {
                Finish(c);
                yield break;
            }
            string pngPath = KanimPaint.PagePath(t);
            byte[] pngOriginal = pngPath != null ? File.ReadAllBytes(pngPath) : null;
            Texture2D decodedOriginal = pngOriginal != null ? KanimPaint.Decode(pngOriginal) : null;
            Color32[] original = t.Page.GetPixels32();
            Color32[] mip1 = t.Page.mipmapCount > 1 ? t.Page.GetPixels32(1) : null;
            Color32[] mip2 = t.Page.mipmapCount > 2 ? t.Page.GetPixels32(2) : null;
            KanimScrub.TryGetBuildFrame(c, 0, out KAnimHashedString sym, out _, out _, out _);
            int W = t.Page.width, H = t.Page.height;
            var wantRect = new RectInt(Mathf.RoundToInt(ArmUv.x * W), Mathf.RoundToInt((1f - ArmUv.w) * H),
                Mathf.RoundToInt((ArmUv.z - ArmUv.x) * W), Mathf.RoundToInt((ArmUv.w - ArmUv.y) * H));
            Check(sym.HashValue == ArmHash && t.Rect.Equals(wantRect) && decodedOriginal != null && KanimPaint.SamePixels(decodedOriginal.GetPixels32(), original),
                $"P0 target is the arm ({sym.HashValue}), rect ({t.Rect.x},{t.Rect.y},{t.Rect.width},{t.Rect.height}) want ({wantRect.x},{wantRect.y},{wantRect.width},{wantRect.height}) on a {W}x{H} page with {t.Page.mipmapCount} mips, the page is its png ({pngPath})");

            // A horizontal 3-texel line through the middle of the rectangle.
            int ly = t.Rect.y + t.Rect.height / 2, lx = t.Rect.x + t.Rect.width / 2 - 1;
            bool mapped = KanimPaint.TexelToWorld(lx, ly, out Vector2 from) & KanimPaint.TexelToWorld(lx + 2, ly, out Vector2 to);
            bool inkDiffers = true;
            for (int k = 0; k < 3; k++)
                inkDiffers &= !Same(original[ly * W + lx + k], Ink);
            int written = mapped ? KanimPaint.Stroke(from, to, Ink, 1, false) : 0;
            yield return null;
            Color32[] painted = t.Page.GetPixels32();
            int onLine = 0, changed = 0, outside = 0;
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int i = y * W + x;
                    bool line = y == ly && x >= lx && x <= lx + 2;
                    if (line && Same(painted[i], Ink)) onLine++;
                    if (!Same(painted[i], original[i])) { changed++; if (!t.Rect.Contains(new Vector2Int(x, y))) outside++; }
                }
            Check(mapped && inkDiffers && written == 3 && onLine == 3 && changed == 3,
                $"P1 line ({lx},{ly})-({lx + 2},{ly}) via world ({from.x:F3},{from.y:F3})-({to.x:F3},{to.y:F3}): {written} written, {onLine}/3 texels inked, {changed} changed in all");
            bool mipsChanged = mip1 != null && mip2 != null && !KanimPaint.SamePixels(t.Page.GetPixels32(1), mip1) && !KanimPaint.SamePixels(t.Page.GetPixels32(2), mip2);
            Check(onLine == 3 && mipsChanged, $"P2 the live page holds it at mip 0 and mips 1 and 2 changed ({mipsChanged})");
            Check(outside == 0, $"P3 no texel outside the rectangle changed ({outside})");

            bool undid = KanimPaint.Undo();
            yield return null;
            bool backToOriginal = KanimPaint.SamePixels(t.Page.GetPixels32(), original);
            bool redid = KanimPaint.Redo();
            yield return null;
            Check(undid && backToOriginal && redid && KanimPaint.SamePixels(t.Page.GetPixels32(), painted),
                $"P4 undo gives back the original ({undid}, {backToOriginal}), redo puts the line back ({redid})");

            // Screenshot mark: a size-8 square inside the rectangle's top-left texel corner (x min, y max).
            KanimPaint.TexelToWorld(t.Rect.x + 4, t.Rect.yMax - 5, out Vector2 corner);
            KanimPaint.Stroke(corner, corner, Ink, 8, false);
            // The save's "mod differences" notice covers the world: press its OK button.
            var okField = typeof(ConfirmDialogScreen).GetField("confirmButton", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            int dismissed = 0;
            foreach (ConfirmDialogScreen dialog in FindObjectsOfType<ConfirmDialogScreen>())
            {
                KButton ok = (okField?.GetValue(dialog) as GameObject)?.GetComponent<KButton>();
                if (ok == null) continue;
                ok.SignalClick(KKeyCode.Mouse0);
                dismissed++;
            }
            LiveLog.Write($"KANIML4 dialogs dismissed before the screenshot: {dismissed}");
            for (int i = 0; i < 5; i++)
                yield return null;
            string shot = Path.Combine(Util.RootFolder(), "kaniml4-painted.png");
            LiveLog.Write($"KANIML4 {LiveLog.Screenshot(shot)}: the line at texel row {ly} and a square in the arm rect's texel corner (x min, y max), world ({corner.x:F3},{corner.y:F3})");
            for (int i = 0; i < 5; i++)
                yield return null;
            KanimPaint.Undo();
            yield return null;

            err = KanimPaint.Save();
            yield return null;
            Texture2D saved = pngPath != null ? KanimPaint.Decode(File.ReadAllBytes(pngPath)) : null;
            bool savedIsPainted = saved != null && KanimPaint.SamePixels(saved.GetPixels32(), painted);
            Texture2D oldPage = t.Page;
            string err2 = KanimEdit.ReloadFromFolder(c, Name, folder, HeldFrame, fresh: true);
            yield return null;
            string err3 = KanimPaint.Begin(c, 0);
            KanimPaint.Target t2 = KanimPaint.Current;
            bool fresh = t2 != null && t2.Page != oldPage;
            bool shows = t2 != null && KanimPaint.SamePixels(t2.Page.GetPixels32(), painted);
            Check(err == null && savedIsPainted && err2 == null && err3 == null && fresh && shows && KanimPaint.UndoCount == 1,
                $"P5 save wrote the painted page ({savedIsPainted}), a fresh reload (new texture {fresh}) shows it ({shows}), undo kept ({KanimPaint.UndoCount})" + Errors(err, err2, err3));

            bool undid2 = KanimPaint.Undo();
            err = KanimPaint.Save();
            yield return null;
            Texture2D restored = pngPath != null ? KanimPaint.Decode(File.ReadAllBytes(pngPath)) : null;
            Check(undid2 && err == null && restored != null && KanimPaint.SamePixels(restored.GetPixels32(), decodedOriginal.GetPixels32()) && KanimPaint.SamePixels(KanimPaint.Current.Page.GetPixels32(), original),
                "P6 undo + save restores the png's pixels exactly" + Errors(err));
            yield return StartCoroutine(Fills());
            yield return StartCoroutine(Picks());
            yield return StartCoroutine(Selects());
            RawViews();
            Palettes();
            if (pngOriginal != null)
                File.WriteAllBytes(pngPath, pngOriginal);
            Finish(c);
        }

        // Fill on the arm's rectangle (0,136,16,56) of livedev_l3test_0.png, counted offline from the
        // shipped file: 500 orange (230,140,40), 256 outline (90,50,10) and 140 clear texels, each one 4-connected
        // region. A line across texel row 164 splits the orange: 250 below it connect to texel (8,160), 240 lie above.
        private const int SplitRow = 164;
        private static readonly Color32 Orange = new Color32(230, 140, 40, 255);

        // Palette. The shipped livedev_l3test_0.png has 4 colours with alpha above 0, counted offline:
        // (120,124,130) x2916, (40,42,46) x684, (230,140,40) x500, (90,50,10) x256.
        private void Palettes()
        {
            List<Color32> page = KanimPaint.PagePalette();
            var want = new[] { new Color32(120, 124, 130, 255), new Color32(40, 42, 46, 255), Orange, new Color32(90, 50, 10, 255) };
            Check(page.Count == want.Length && page.Zip(want, Same).All(x => x), $"C1 page palette, most used first: {string.Join(" ", page)}");

            string dir = Path.Combine(Path.GetTempPath(), "livedev-kaniml4");
            Directory.CreateDirectory(dir);
            string gpl = Path.Combine(dir, "test.gpl"), hex = Path.Combine(dir, "test.hex"), bad = Path.Combine(dir, "bad.hex");
            File.WriteAllText(gpl, "GIMP Palette\nName: test\nColumns: 4\n# comment\n230 140  40\tOrange\n  0   0 255 Blue\n\n255 255 255\n");
            File.WriteAllText(hex, "#e68c28\n0000ff\n\nffffff80\n");
            File.WriteAllText(bad, "e68c28\n12345\n");
            string e1 = KanimPaint.ReadPalette(gpl, out List<Color32> g);
            Check(e1 == null && g.Count == 3 && Same(g[0], Orange) && Same(g[1], new Color32(0, 0, 255, 255)) && Same(g[2], new Color32(255, 255, 255, 255)),
                $"C2 .gpl import (header, Name/Columns, comment, tab and name, blank line): {string.Join(" ", g)}" + Errors(e1));
            string e2 = KanimPaint.ReadPalette(hex, out List<Color32> h);
            Check(e2 == null && h.Count == 3 && Same(h[0], Orange) && Same(h[1], new Color32(0, 0, 255, 255)) && Same(h[2], new Color32(255, 255, 255, 128)),
                $"C3 .hex import (# prefix, RRGGBB, RRGGBBAA, blank line): {string.Join(" ", h)}" + Errors(e2));
            string e3 = KanimPaint.ReadPalette(bad, out _);
            Check(e3 != null && e3.StartsWith("line 2:", StringComparison.Ordinal), $"C4 a bad line is refused with its line number: {e3}");
            Directory.Delete(dir, true);
        }

        // Rectangle selection on the arm's rectangle: its orange is texels x 3-12, y 139-188 (500), counted
        // offline from the shipped png. The selection x 1-6, y 150-169 holds 80 of them (x 3-6) and 40 outline (x 1-2).
        private IEnumerator Selects()
        {
            KanimPaint.Target t = KanimPaint.Current;
            int W = t.Page.width;
            RectInt r = t.Rect;
            var want = new RectInt(1, 150, 6, 20);
            Color32[] original = t.Page.GetPixels32();
            int undo0 = KanimPaint.UndoCount;
            Vector2 World(int x, int y) { KanimPaint.TexelToWorld(x, y, out Vector2 w); return w; }
            int Changed(Color32[] a, Color32[] b, bool inside)
            {
                int n = 0;
                for (int i = 0; i < a.Length; i++)
                    if (!Same(a[i], b[i]) && want.Contains(new Vector2Int(i % W, i / W)) == inside) n++;
                return n;
            }

            bool clipped = KanimPaint.Select(World(r.xMax + 5, r.yMax - 1), World(10, 185));
            RectInt? c1 = KanimPaint.Selection;
            bool missed = KanimPaint.Select(World(r.xMax + 2, r.y), World(r.xMax + 6, r.y + 4));
            RectInt? c2 = KanimPaint.Selection;
            bool set = KanimPaint.Select(World(6, 169), World(1, 150));
            Check(clipped && c1.Equals(new RectInt(10, 185, 6, 7)) && !missed && c2.Equals(c1) && set && KanimPaint.Selection.Equals(want),
                $"Selection check: select: corners past the rect clip to {c1}, a span off the rect is refused ({missed}) and keeps it, reversed corners give {KanimPaint.Selection} want {want}");

            int line = KanimPaint.Stroke(World(r.x, 160), World(r.xMax - 1, 160), Ink, 1, false);
            yield return null;
            Color32[] s2 = t.Page.GetPixels32();
            Check(line == want.width && Changed(s2, original, true) == want.width && Changed(s2, original, false) == 0,
                $"Selection check: a brush line across row 160 writes only the selection: {line} written, {Changed(s2, original, true)} changed inside, {Changed(s2, original, false)} outside (want {want.width}, 0)");
            KanimPaint.Undo();
            yield return null;

            var green = new Color32(0, 255, 0, 255);
            int filled = KanimPaint.Fill(World(4, 155), green, 0, true);
            yield return null;
            Color32[] s3 = t.Page.GetPixels32();
            Check(filled == 80 && Changed(s3, original, true) == 80 && Changed(s3, original, false) == 0,
                $"Selection check: contiguous fill from (4,155) stops at the selection: {filled} written, {Changed(s3, original, false)} changed outside (want 80, 0)");

            int refused = KanimPaint.Fill(World(8, 160), green, 0, false);
            int undo1 = KanimPaint.UndoCount;
            KanimPaint.ClearSelection();
            filled = KanimPaint.Fill(World(8, 160), green, 0, false);
            yield return null;
            Color32[] s4 = t.Page.GetPixels32();
            int greens = 0, orange = 0;
            for (int y = r.y; y < r.yMax; y++)
                for (int x = r.x; x < r.xMax; x++)
                {
                    if (Same(s4[y * W + x], green)) greens++;
                    if (Same(s4[y * W + x], Orange)) orange++;
                }
            Check(refused == 0 && undo1 == undo0 + 1 && KanimPaint.Selection == null && filled == 420 && greens == 500 && orange == 0,
                $"Selection check: a seed outside the selection fills nothing ({refused}, no undo step); cleared, the global fill takes the other {filled} orange (want 420; {greens} green, {orange} orange left)");

            int undone = 0;
            while (KanimPaint.UndoCount > undo0 && KanimPaint.Undo())
                undone++;
            yield return null;
            Check(undone == 2 && KanimPaint.SamePixels(t.Page.GetPixels32(), original), $"Selection check: {undone} undos give back the original page");
        }

        // Raw view: the arm's rect (0,136,16,56) and the selection (1,150,6,20) on the 256x256 page, as UVs from
        // the top-left in Klei's flipped binding; the look itself is a playtest verdict.
        private void RawViews()
        {
            KanimPaint.Target t = KanimPaint.Current;
            KanimPaint.RawUv(t, t.Rect, out Vector2 a0, out Vector2 a1);
            KanimPaint.RawUv(t, new RectInt(1, 150, 6, 20), out Vector2 s0, out Vector2 s1);
            Check(a0 == new Vector2(0f, 0.25f) && a1 == new Vector2(0.0625f, 0.46875f) && s0 == new Vector2(1f / 256, 1f - 170f / 256) && s1 == new Vector2(7f / 256, 1f - 150f / 256),
                $"R1 raw view UVs: rect {a0}-{a1} want (0, 0.25)-(0.0625, 0.46875), selection ({s0.x:F6},{s0.y:F6})-({s1.x:F6},{s1.y:F6})");
            bool renderer = ImGuiRenderer.GetInstance() != null;
            IntPtr id = renderer ? ImGuiEx.GetTextureId(t.Page) : IntPtr.Zero;
            IntPtr again = renderer ? ImGuiEx.GetTextureId(t.Page) : IntPtr.Zero;
            Check(renderer && id != IntPtr.Zero && id == again, $"R2 the page binds as an ImGui texture: renderer {renderer}, id {id}, same id again {id == again}");
        }

        // Picker: reads the raw texel, inside the target rectangle only, and changes nothing.
        private IEnumerator Picks()
        {
            KanimPaint.Target t = KanimPaint.Current;
            RectInt r = t.Rect;
            Color32[] before = t.Page.GetPixels32();
            int undo0 = KanimPaint.UndoCount, redo0 = KanimPaint.RedoCount;
            Vector2 World(int x, int y) { KanimPaint.TexelToWorld(x, y, out Vector2 w); return w; }

            bool a = KanimPaint.Pick(World(8, 160), out Color32 orange);
            bool b = KanimPaint.Pick(World(r.x, r.y), out Color32 corner);
            Check(a && b && Same(orange, Orange) && Same(corner, new Color32(0, 0, 0, 0)),
                $"K1 picks the raw texels: (8,160) {orange} want {Orange}, ({r.x},{r.y}) {corner} want clear");
            bool outside = KanimPaint.Pick(World(r.xMax + 4, r.y + 4), out _);
            Check(!outside, $"K2 a texel outside the rectangle is not picked ({outside})");

            var violet = new Color32(120, 20, 200, 255);
            KanimPaint.Stroke(World(8, 160), World(8, 160), violet, 1, false);
            yield return null;
            bool c = KanimPaint.Pick(World(8, 160), out Color32 painted);
            KanimPaint.Undo();
            yield return null;
            bool d = KanimPaint.Pick(World(8, 160), out Color32 undone);
            Check(c && d && Same(painted, violet) && Same(undone, Orange), $"K3 picks the painted texel ({painted}) and, after undo, the original ({undone})");
            Check(KanimPaint.UndoCount == undo0 && KanimPaint.SamePixels(t.Page.GetPixels32(), before),
                $"K4 picking changed nothing: page same, undo {KanimPaint.UndoCount} (was {undo0}), redo {KanimPaint.RedoCount} (was {redo0}, +1 for the undone stroke)");
        }

        private IEnumerator Fills()
        {
            KanimPaint.Target t = KanimPaint.Current;
            int W = t.Page.width;
            RectInt r = t.Rect;
            Color32[] original = t.Page.GetPixels32();
            int undo0 = KanimPaint.UndoCount;
            Vector2 World(int x, int y) { KanimPaint.TexelToWorld(x, y, out Vector2 w); return w; }
            int Count(Color32[] px, Func<int, int, bool> pred)
            {
                int n = 0;
                for (int y = r.y; y < r.yMax; y++)
                    for (int x = r.x; x < r.xMax; x++)
                        if (pred(x, y)) n++;
                return n;
            }

            int line = KanimPaint.Stroke(World(r.x, SplitRow), World(r.xMax - 1, SplitRow), Ink, 1, false);
            yield return null;
            Color32[] split = t.Page.GetPixels32();
            Check(line == r.width && Count(split, (x, y) => y == SplitRow && Same(split[y * W + x], Ink)) == r.width,
                $"F0 split line across row {SplitRow}: {line} written");

            var green = new Color32(0, 255, 0, 255);
            int filled = KanimPaint.Fill(World(8, 160), green, 0, true);
            yield return null;
            Color32[] f1 = t.Page.GetPixels32();
            int changed = Count(f1, (x, y) => !Same(f1[y * W + x], split[y * W + x]));
            int greens = Count(f1, (x, y) => Same(f1[y * W + x], green));
            Check(filled == 250 && changed == 250 && greens == 250 && Same(f1[170 * W + 8], Orange),
                $"F1 contiguous fill from (8,160): {filled} written, {changed} changed, {greens} green, (8,170) still orange {Same(f1[170 * W + 8], Orange)} (want 250)");

            var blue = new Color32(0, 0, 255, 255);
            filled = KanimPaint.Fill(World(8, 170), blue, 0, false);
            yield return null;
            Color32[] f2 = t.Page.GetPixels32();
            int orange = Count(f2, (x, y) => Same(f2[y * W + x], Orange));
            int blues = Count(f2, (x, y) => Same(f2[y * W + x], blue));
            Check(filled == 240 && orange == 0 && blues == 240 && Count(f2, (x, y) => Same(f2[y * W + x], green)) == 250,
                $"F2 global fill of orange from (8,170): {filled} written, {blues} blue, {orange} orange left (want 240, 0)");

            var white = new Color32(255, 255, 255, 255);
            filled = KanimPaint.Fill(World(8, 170), white, 255, false);
            yield return null;
            Color32[] f3 = t.Page.GetPixels32();
            int whites = Count(f3, (x, y) => Same(f3[y * W + x], white));
            int outside = 0;
            for (int i = 0; i < f3.Length; i++)
                if (!r.Contains(new Vector2Int(i % W, i / W)) && !Same(f3[i], original[i])) outside++;
            Check(filled == r.width * r.height && whites == r.width * r.height && outside == 0,
                $"F3 tolerance 255 fills the whole rectangle: {filled} written, {whites} white of {r.width * r.height}, {outside} changed outside");

            int undone = 0;
            while (KanimPaint.UndoCount > undo0 && KanimPaint.Undo())
                undone++;
            yield return null;
            Check(undone == 4 && KanimPaint.SamePixels(t.Page.GetPixels32(), original),
                $"F4 {undone} undos give back the original page");
        }

        private static bool Same(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;

        private static string Errors(params string[] errs)
        {
            string s = "";
            foreach (string e in errs)
                if (e != null) s += ": " + e;
            return s;
        }

        private void Finish(KBatchedAnimController c)
        {
            KanimScrub.Release();
            if (c != null)
                Util.KDestroyGameObject(c.gameObject);
            Verdict();
        }

        private bool Check(bool ok, string what)
        {
            if (ok) pass++; else fail++;
            LiveLog.Write("KANIML4 " + (ok ? "PASS -- " : "FAIL -- ") + what);
            return ok;
        }

        private void Verdict()
        {
            string line = $"RIG-VERDICT rig=KANIML4 outcome={(fail == 0 && pass > 0 ? "PASS" : "FAIL")} pass={pass} fail={fail} simsec=0";
            LiveLog.Write(line);
            Debug.Log(line);
        }
    }
}
