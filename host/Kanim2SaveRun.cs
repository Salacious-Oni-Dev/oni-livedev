using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace OniLiveDev
{
    /// <summary>
    /// Runs the kanim2 live self-check. Armed by <see cref="Flag"/>. It runs on the canary's two kanim2
    /// files, deployed data-only as the mod Kanim2Canary: Kanim2Canary (atlas: keep, one page) and Kanim2CanaryPack
    /// (atlas: pack). It goes through the studio's own edit and paint calls (KanimEdit, KanimPaint), which route into
    /// <see cref="Kanim2Save"/>.
    ///     the probe is on, both kanims are loaded and each one's kanim2 file is known (Kanim2Loader.SourceFile).
    ///   N1-N3 nudge: bank "on" frame 0, element 0 (ca_lights) moves +4 in x through KanimEdit.SetElementTransform. N1 the
    ///       save returns no error. N2 the text diff is exactly one line: that element's line, with only the 5th
    ///       transform number changed by +2 (the text holds half of the binary m02 value). N3 one frame later the held frame shows it, and the kanim is a new
    ///       generation (a new Assets.GetAnim object, held by the controller).
    ///   U1-U2 undo: the original transform is set back through the same call. U1 the text is the original byte for
    ///       byte. U2 one frame later the held frame shows the original.
    ///    paint on atlas: keep: a 3-texel line through KanimPaint.Stroke on element 0, then KanimPaint.Save. The
    ///       save returns no error, the page PNG changed and the text did not. One frame later a fresh paint target
    ///       on the reloaded page holds what the working copy held at the stroke (SAI's dab feathers, so not pure ink). The page PNG is put back and reloaded (cleanup).
    ///   H1-H4 Ctrl+Z (kanim2, KanimStudio.History, what the inspector's undo edit button and Ctrl+Z call): the nudge
    ///       again, then H1 History.UndoOne puts the text back byte for byte, H2 one frame later the held frame shows the
    ///       original, H3 History.RedoOne puts the nudged text back and the next frame shows it, H4 UndoOne again (cleanup)
    ///       and the text is the original.
    ///   Q0-Q4 paint on atlas: pack (kanim2): Q0 KanimPaint.Begin on Kanim2CanaryPack opens a target whose CPU copy
    ///       holds art (the GPU-built page was read back). Q1 a save with no stroke maps every texel of the rect to its
    ///       frame image and finds 0 changed (the readback and the mapping are exact) and writes nothing. Q2 a 3-texel
    ///       stroke, KanimPaint.Save: no error, only .png frame images changed, the kanim2 text did not, and no more texels
    ///       changed than the stroke wrote. Q3 one frame later a fresh target on the re-packed page holds the painted
    ///       texels. Q4 the frame images are put back and reloaded (cleanup), every file in the folder as before.
    /// The last line is "RIG-VERDICT rig=KANIM2K4 outcome=PASS|FAIL pass=n fail=n simsec=0".
    /// </summary>
    internal sealed class Kanim2SaveRun : MonoBehaviour
    {
        public const string Flag = "--livedev-kanim2-k4";
        private const string Keep = "Kanim2Canary", Pack = "Kanim2CanaryPack", Bank = "on";
        private static readonly Color32 Ink = new Color32(255, 0, 255, 255);

        private int pass, fail;
        private readonly List<KBatchedAnimController> made = new List<KBatchedAnimController>();

        public static void ArmIfRequested()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), Flag) < 0)
                return;
            var go = new GameObject("OniLiveDev.Kanim2SaveRun");
            DontDestroyOnLoad(go);
            go.AddComponent<Kanim2SaveRun>();
            // The kanim2 loader is off until a mod turns it on (the framework Kanim2Loader, Enabled); the canary
            // DLL did (Canary), the data-only canary cannot, so the armed check turns it on here,
            // in OnLoad, before the Animation pass.
            PropertyInfo enabled = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "OniFramework")
                ?.GetType("OniFramework.Kanim2.Kanim2Loader")?.GetProperty("Enabled", BindingFlags.Public | BindingFlags.Static);
            enabled?.SetValue(null, true);
            LiveLog.Write("KANIM2K4 armed (Kanim2Loader.Enabled " + (enabled != null ? "set" : "not found") + ")");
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

            string keepFile = Kanim2Save.SourceOf(Keep), packFile = Kanim2Save.SourceOf(Pack);
            KAnimFile keepAnim = Assets.GetAnim(Keep + "_kanim"), packAnim = Assets.GetAnim(Pack + "_kanim");
            if (!Check(keepFile != null && packFile != null && keepAnim != null && packAnim != null,
                    $"S0 both kanims loaded and their kanim2 files known: keep={keepFile} pack={packFile} ({keepAnim != null},{packAnim != null})"))
            {
                Finish();
                yield break;
            }

            Vector3 at = Camera.main.transform.position;
            at.z = Grid.GetLayerZ(Grid.SceneLayer.Front);
            KBatchedAnimController c = FXHelpers.CreateEffect(Keep + "_kanim", at);
            made.Add(c);
            c.Play(Bank, KAnim.PlayMode.Loop);
            CameraController.Instance.SnapTo(at, 6f);
            for (int i = 0; i < 10; i++)
                yield return null;
            KanimScrub.Hold(c);
            KanimScrub.SetFrame(0);
            yield return null;

            // ---- N: nudge, saved into the text
            string text0 = File.ReadAllText(keepFile);
            bool got = KanimEdit.TryGetElement(c, 0, out Matrix2x3 m0);
            Matrix2x3 want = m0;
            want.m02 += 4f;
            KAnimFile gen0 = Assets.GetAnim(Keep + "_kanim");
            string err = got ? KanimEdit.SetElementTransform(c, 0, want) : "element 0 not readable";
            Check(err == null, "N1 nudge saved" + (err != null ? ": " + err : ""));
            string text1 = File.ReadAllText(keepFile);
            Check(OneLineNudge(text0, text1, out string diff), "N2 text diff is element 0's line only, 5th number +2 (the text holds half of .bytes m02, Kanim2Convert.Half): " + diff);
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 now);
            KAnimFile gen1 = Assets.GetAnim(Keep + "_kanim");
            bool held = c.AnimFiles != null && c.AnimFiles.Contains(gen1);
            Check(Same(now, want) && gen1 != null && gen1 != gen0 && held && KanimScrub.Holds(c),
                $"N3 next frame shows it: x {m0.m02:F2} -> {now.m02:F2} want {want.m02:F2}, new generation {gen1 != gen0} ({gen1?.name}), held by the controller {held}");

            // ---- U: the reverse edit restores the text
            err = KanimEdit.SetElementTransform(c, 0, m0);
            string text2 = File.ReadAllText(keepFile);
            Check(err == null && text2 == text0, "U1 reverse edit restores the text byte for byte" + (err != null ? ": " + err : $" (len {text2.Length} vs {text0.Length})"));
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 back);
            Check(Same(back, m0), $"U2 next frame shows the original: x {back.m02:F2} want {m0.m02:F2}");

            // ---- H: Ctrl+Z through KanimStudio.History (kanim2)
            err = KanimEdit.SetElementTransform(c, 0, want);
            string textH = File.ReadAllText(keepFile);
            yield return null;
            string undoErr = err ?? KanimStudio.History.UndoOne();
            Check(undoErr == null && File.ReadAllText(keepFile) == text0 && textH != text0,
                "H1 Ctrl+Z (History.UndoOne) puts the text back byte for byte" + (undoErr != null ? ": " + undoErr : ""));
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 hb);
            Check(Same(hb, m0), $"H2 next frame shows the original: x {hb.m02:F2} want {m0.m02:F2}");
            string redoErr = KanimStudio.History.RedoOne();
            bool redoText = File.ReadAllText(keepFile) == textH;
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 hr);
            Check(redoErr == null && redoText && Same(hr, want),
                $"H3 Ctrl+Y (History.RedoOne) puts the nudge back: text {redoText}, x {hr.m02:F2} want {want.m02:F2}" + (redoErr != null ? ": " + redoErr : ""));
            undoErr = KanimStudio.History.UndoOne();
            yield return null;
            KanimEdit.TryGetElement(c, 0, out Matrix2x3 hu);
            Check(undoErr == null && File.ReadAllText(keepFile) == text0 && Same(hu, m0),
                $"H4 Ctrl+Z again: the original text, x {hu.m02:F2}" + (undoErr != null ? ": " + undoErr : ""));

            // ---- P: paint on atlas: keep saves into the page PNG
            string pagePath = Kanim2Save.PagePath(Keep, 0, out string pageWhy);
            byte[] png0 = pagePath != null ? File.ReadAllBytes(pagePath) : null;
            err = pagePath == null ? pageWhy : KanimPaint.Begin(c, 0);
            KanimPaint.Target t = KanimPaint.Current;
            if (Check(err == null && t != null, $"P0 keep page {pagePath} targeted" + (err != null ? ": " + err : "")))
            {
                int W = t.Page.width;
                int ly = t.Rect.y + t.Rect.height / 2, lx = t.Rect.x + t.Rect.width / 2 - 1;
                bool mapped = KanimPaint.TexelToWorld(lx, ly, out Vector2 from) & KanimPaint.TexelToWorld(lx + 2, ly, out Vector2 to);
                Color32[] workBefore = (Color32[])t.Work.Clone();
                int written = mapped ? KanimPaint.Stroke(from, to, Ink, 1, false) : 0;
                // The brush is SAI's raster dab (KanimPaint.Ink.Profile): a size-1 hard tip lays ~0.85 coverage and
                // feathers its neighbours, so the check is what the working copy holds at the stroke, not pure Ink.
                Color32[] inkWant = new Color32[3];
                bool differs = false;
                for (int k = 0; k < 3; k++)
                {
                    inkWant[k] = t.Work[ly * W + lx + k];
                    differs |= !Same(inkWant[k], workBefore[ly * W + lx + k]);
                }
                yield return null;
                err = KanimPaint.Save();
                byte[] png1 = File.ReadAllBytes(pagePath);
                string text3 = File.ReadAllText(keepFile);
                Check(err == null && written > 0 && !SameBytes(png0, png1) && text3 == text0,
                    $"P1 paint saved into {Path.GetFileName(pagePath)}: {written} texel writes, png changed {!SameBytes(png0, png1)}, text unchanged {text3 == text0}" + (err != null ? ": " + err : ""));
                yield return null;
                err = KanimPaint.Begin(c, 0);
                KanimPaint.Target t2 = KanimPaint.Current;
                int inked = 0;
                if (err == null && t2 != null)
                {
                    Color32[] px = t2.Page.GetPixels32();
                    for (int k = 0; k < 3; k++)
                        if (Same(px[ly * W + lx + k], inkWant[k])) inked++;
                }
                Check(err == null && t2 != null && t2 != t && inked == 3 && differs,
                    $"P2 next frame: the reloaded page holds the painted texels ({inked}/3 at ({lx},{ly}) equal the working copy, ink differs from the original {differs})" + (err != null ? ": " + err : ""));
                try
                {
                    File.WriteAllBytes(pagePath, png0);
                    err = Kanim2Save.Reload(c, Keep, 0);
                }
                catch (Exception ex) { err = ex.Message; }
                Check(err == null && SameBytes(File.ReadAllBytes(pagePath), png0), "P3 page put back and reloaded" + (err != null ? ": " + err : ""));
            }

            // ---- Q: paint on atlas: pack saves into the frame images (kanim2)
            KanimScrub.Release();
            KBatchedAnimController p = FXHelpers.CreateEffect(Pack + "_kanim", at + new Vector3(4f, 0f, 0f));
            made.Add(p);
            p.Play(Bank, KAnim.PlayMode.Loop);
            for (int i = 0; i < 10; i++)
                yield return null;
            KanimScrub.Hold(p);
            KanimScrub.SetFrame(0);
            yield return null;
            string packDir = Path.GetDirectoryName(packFile);
            Dictionary<string, byte[]> before = Files(packDir);
            err = KanimPaint.Begin(p, 0);
            KanimPaint.Target q = KanimPaint.Current;
            int opaque = 0;
            if (err == null && q != null)
                for (int y = q.Rect.y; y < q.Rect.yMax; y++)
                    for (int x = q.Rect.x; x < q.Rect.xMax; x++)
                        if (q.Work[y * q.Page.width + x].a != 0) opaque++;
            if (!Check(err == null && q != null && q.Name == Pack && opaque > 0,
                    $"Q0 pack page targeted, its CPU copy holds the art: {opaque} opaque texels in rect {q?.Rect}" + (err != null ? ": " + err : "")))
            {
                Finish();
                yield break;
            }
            err = Kanim2Save.SavePackPaint(q, out string dry);
            Check(err == null && Kanim2Save.LastPackTexels == 0 && Unchanged(before, Files(packDir)),
                "Q1 no-stroke save: every texel of the rect equals its frame image, nothing written: " + (err ?? dry));
            int QW = q.Page.width;
            int qy = q.Rect.y + q.Rect.height / 2, qx = q.Rect.x + q.Rect.width / 2 - 1;
            bool qmapped = KanimPaint.TexelToWorld(qx, qy, out Vector2 qfrom) & KanimPaint.TexelToWorld(qx + 2, qy, out Vector2 qto);
            Color32[] qBefore = (Color32[])q.Work.Clone();
            int qwritten = qmapped ? KanimPaint.Stroke(qfrom, qto, Ink, 1, false) : 0;
            var qWant = new Color32[3];
            bool qDiffers = false;
            for (int k = 0; k < 3; k++)
            {
                qWant[k] = q.Work[qy * QW + qx + k];
                qDiffers |= !Same(qWant[k], qBefore[qy * QW + qx + k]);
            }
            int strokeTexels = 0;
            for (int i = 0; i < q.Work.Length; i++)
                if (!Same(q.Work[i], qBefore[i])) strokeTexels++;
            yield return null;
            err = KanimPaint.Save();
            Dictionary<string, byte[]> afterSave = Files(packDir);
            var changedFiles = afterSave.Keys.Where(k => !before.ContainsKey(k) || !SameBytes(before[k], afterSave[k])).ToList();
            bool textSame = SameBytes(before[Path.GetFileName(packFile)], afterSave[Path.GetFileName(packFile)]);
            Check(err == null && qwritten > 0 && changedFiles.Count > 0 && changedFiles.All(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) &&
                    textSame && Kanim2Save.LastPackTexels > 0 && Kanim2Save.LastPackTexels <= strokeTexels * changedFiles.Count,
                $"Q2 pack paint saved into {string.Join(", ", changedFiles.ToArray())}: {qwritten} texel writes, {Kanim2Save.LastPackTexels} texels saved (stroke changed {strokeTexels}), text unchanged {textSame}" + (err != null ? ": " + err : ""));
            yield return null;
            err = KanimPaint.Begin(p, 0);
            KanimPaint.Target q2 = KanimPaint.Current;
            int qInked = 0;
            if (err == null && q2 != null && q2 != q)
            {
                int dx = q2.Rect.x - q.Rect.x, dy = q2.Rect.y - q.Rect.y, W2 = q2.Page.width;
                for (int k = 0; k < 3; k++)
                    if (Same(q2.Work[(qy + dy) * W2 + qx + dx + k], qWant[k])) qInked++;
            }
            Check(err == null && q2 != null && q2 != q && q2.Page != q.Page && qInked == 3 && qDiffers,
                $"Q3 next frame: the re-packed page holds the painted texels ({qInked}/3, rect {q.Rect} -> {q2?.Rect}, new page {q2 != null && q2.Page != q.Page}, ink differs {qDiffers})" + (err != null ? ": " + err : ""));
            try
            {
                foreach (string f in changedFiles)
                {
                    string full = Path.Combine(packDir, f);
                    if (before.TryGetValue(f, out byte[] b)) File.WriteAllBytes(full, b); else File.Delete(full);
                }
                err = Kanim2Save.Reload(p, Pack, 0);
            }
            catch (Exception ex) { err = ex.Message; }
            Check(err == null && Unchanged(before, Files(packDir)), $"Q4 frame images put back and reloaded, {before.Count} files as before" + (err != null ? ": " + err : ""));

            Finish();
        }

        /// <summary>True when <paramref name="b"/> is <paramref name="a"/> with exactly one line changed, an element line
        /// whose 5th transform number grew by 4 and whose other numbers are equal.</summary>
        private static bool OneLineNudge(string a, string b, out string diff)
        {
            string[] la = a.Split('\n'), lb = b.Split('\n');
            diff = $"{la.Length} -> {lb.Length} lines";
            if (la.Length != lb.Length) return false;
            var changed = Enumerable.Range(0, la.Length).Where(i => la[i] != lb[i]).ToList();
            diff = changed.Count + " changed line(s)" + string.Concat(changed.Take(3).Select(i => $" | {i + 1}: '{la[i].Trim()}' -> '{lb[i].Trim()}'"));
            if (changed.Count != 1) return false;
            double[] na = Transform(la[changed[0]]), nb = Transform(lb[changed[0]]);
            if (na == null || nb == null || na.Length != 6 || nb.Length != 6) return false;
            for (int k = 0; k < 6; k++)
                if (k == 4 ? Math.Abs(nb[k] - na[k] - 2) > 1e-3 : Math.Abs(nb[k] - na[k]) > 1e-6) return false;
            return true;
        }

        private static double[] Transform(string line)
        {
            int at = line.IndexOf("transform: [", StringComparison.Ordinal);
            if (at < 0) return null;
            int end = line.IndexOf(']', at);
            if (end < 0) return null;
            try
            {
                return line.Substring(at + 12, end - at - 12).Split(',')
                    .Select(s => double.Parse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
            }
            catch (FormatException) { return null; }
        }

        private static Dictionary<string, byte[]> Files(string dir)
        {
            var d = new Dictionary<string, byte[]>();
            foreach (string f in Directory.GetFiles(dir))
                d[Path.GetFileName(f)] = File.ReadAllBytes(f);
            return d;
        }

        private static bool Unchanged(Dictionary<string, byte[]> a, Dictionary<string, byte[]> b) =>
            a.Count > 0 && a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out byte[] v) && SameBytes(kv.Value, v));

        private static bool Same(Matrix2x3 a, Matrix2x3 b)
        {
            const float e = 1e-3f;
            return Math.Abs(a.m00 - b.m00) < e && Math.Abs(a.m01 - b.m01) < e && Math.Abs(a.m02 - b.m02) < e &&
                   Math.Abs(a.m10 - b.m10) < e && Math.Abs(a.m11 - b.m11) < e && Math.Abs(a.m12 - b.m12) < e;
        }

        private static bool Same(Color32 a, Color32 b) => a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private bool Check(bool ok, string what)
        {
            if (ok) pass++; else fail++;
            LiveLog.Write("KANIM2K4 " + (ok ? "PASS -- " : "FAIL -- ") + what);
            return ok;
        }

        private void Finish()
        {
            KanimScrub.Release();
            foreach (KBatchedAnimController k in made)
                if (k != null) Util.KDestroyGameObject(k.gameObject);
            string line = $"RIG-VERDICT rig=KANIM2K4 outcome={(fail == 0 && pass > 0 ? "PASS" : "FAIL")} pass={pass} fail={fail} simsec=0";
            LiveLog.Write(line);
            Debug.Log(line);
        }
    }
}
