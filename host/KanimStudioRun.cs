using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace OniLiveDev
{
    /// <summary>
    /// The live check for the kanim creator, opt-in with <c>--livedev-kanim-l5</c>. With a save loaded it
    /// makes a kanim from nothing in the LiveDevTest mod (the mod that holds livedev_l3test) through KanimStudio,
    /// the calls the panel's buttons make, and deletes it again at the end. The name carries the time
    /// (livedev_l5t_HHmmss), so a folder a crashed run left behind, loaded at the next boot, never collides;
    /// such folders are deleted at the start.
    ///
    ///   N0  create: the folder holds the triplet, the game has <c>&lt;name&gt;_kanim</c>, no preview yet;
    ///   N1  the preview is refused while the build has no symbol;
    ///     a 16x16 blank symbol "body" lands at page (0,0), W = H = 32, and the preview spawns;
    ///     "arm" imported from a 20x10 PNG with a 12x6 opaque block is trimmed to it and lands at (17,0)
    ///       (a 1 px gutter right of body), its red pixels on the saved page;
    ///     a 300x8 symbol "wide" does not fit 256 wide: the page grows to 512x256, it lands at (30,0), the
    ///       earlier frames keep their pixels and their u halves;
    ///     a second, 4x4 frame of "arm";
    ///   E1  body and arm go into frame 0 of bank idle, four copies of it make five frames, and the live
    ///       preview plays five frames;
    ///   E2  frame 4's arm turned 90 degrees and moved (40, 20) through the edit path on the held preview;
    ///     frames 0 and 4 marked as keys: the sidecar holds [0, 4];
    ///     bake: 3 frames rewritten; in the file frame 2's arm is turned 45 degrees at (20, 10), body unchanged;
    ///     the live preview, held on frame 2, shows the baked transform;
    ///     the files on disk parse and write back byte-equal, and the game's data matches them;
    ///   F1  refusals change nothing: the same name again, a bake of a bank with fewer than two keys;
    ///   O1  building override: a building (the Printing Pod when there is one) shows the kanim's idle bank;
    ///   O2  60 frames later it still plays idle (its state machine's anims are not in the kanim);
    ///   O3  a studio save while it shows reaches it (the new generation);
    ///   O4  restore gives it its own anim files and anim back;
    ///   C1  cleanup: no override left, the folder and the sidecar are gone.
    ///
    /// A screenshot (kaniml5-override.png) is taken while the building shows the kanim: the look is a
    /// playtest verdict. The last line is "RIG-VERDICT rig=KANIML5 outcome=PASS|FAIL pass=n fail=n simsec=0".
    /// </summary>
    internal sealed class KanimStudioRun : MonoBehaviour
    {
        public const string Flag = "--livedev-kanim-l5";
        private const string Prefix = "livedev_l5t_";
        private const string Bank = "idle";
        private static readonly Color32 Red = new Color32(200, 50, 50, 255);

        private int pass, fail;
        private string kname, folder, sidecar;

        public static void ArmIfRequested()
        {
            if (Array.IndexOf(Environment.GetCommandLineArgs(), Flag) < 0)
                return;
            var go = new GameObject("OniLiveDev.KanimStudioRun");
            DontDestroyOnLoad(go);
            go.AddComponent<KanimStudioRun>();
            LiveLog.Write("KANIML5 armed");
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

            string l3 = KanimEdit.SourceFolder("livedev_l3test");
            string modRoot = l3 != null ? Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(l3))) : null;
            if (!Check(modRoot != null && Directory.Exists(modRoot), $"the LiveDevTest mod is found ({modRoot})"))
            {
                Verdict();
                yield break;
            }
            string assets = Path.Combine(Path.Combine(modRoot, "anim"), "assets");
            foreach (string stale in Directory.GetDirectories(assets, Prefix + "*"))
            {
                Directory.Delete(stale, true);
                LiveLog.Write("KANIML5 deleted a stale folder " + stale);
            }
            kname = Prefix + System.DateTime.Now.ToString("HHmmss");
            folder = Path.Combine(assets, kname);
            sidecar = KanimInterp.SidecarPath(modRoot, kname);
            CameraController.Instance.SnapTo(Camera.main.transform.position, 6f);

            // N0, N1
            string err = KanimStudio.Create(modRoot, kname, Bank);
            string[] made = Directory.Exists(folder) ? Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToArray() : new string[0];
            bool triplet = made.SequenceEqual(new[] { kname + "_0.png", kname + "_anim.bytes", kname + "_build.bytes" });
            Check(err == null && triplet && Assets.GetAnim(kname + "_kanim") != null && KanimStudio.Preview == null,
                $"N0 created {kname}: files [{string.Join(", ", made)}], loaded {Assets.GetAnim(kname + "_kanim") != null}, no preview yet {KanimStudio.Preview == null}" + Errors(err));
            string refused = KanimStudio.ShowPreview();
            Check(refused != null && refused.Contains("no symbol yet") && KanimStudio.Preview == null, $"N1 the preview is refused with no symbol: {refused}");
            if (err != null)
            {
                Finish();
                yield break;
            }

                        err = KanimStudio.AddSymbol("body", 16, 16);
            yield return null;
            Read(out KanimModel.Build b, out KanimModel.Anim a, out KanimAtlas.Page page);
            KanimModel.SymbolFrame body = b != null ? KanimCreate.Find(b, "body")?.Frames[0] : null;
            Check(err == null && body != null && page != null && page.W == 256 && page.H == 256 && Px(body, page).ToString() == "(0,0 16x16)" && body.W == 32 && body.H == 32 && KanimStudio.Preview != null,
                $"Selection check: blank body: {(body != null ? Px(body, page).ToString() : "missing")} W {body?.W} H {body?.H} on {page?.W}x{page?.H}, preview {KanimStudio.Preview != null}" + Errors(err));

                        string png = Path.Combine(Path.GetTempPath(), "livedev-kaniml5-arm.png");
            File.WriteAllBytes(png, ArmPng());
            err = KanimStudio.AddSymbol("arm", 0, 0, png);
            File.Delete(png);
            yield return null;
            Read(out b, out a, out page);
            KanimModel.SymbolFrame arm = b != null ? KanimCreate.Find(b, "arm")?.Frames[0] : null;
            int reds = arm != null ? Count(page, Px(arm, page), Red) : 0;
            bool gutterClear = page != null && page.Rgba[(0 * page.W + 16) * 4 + 3] == 0;
            Check(err == null && arm != null && Px(arm, page).ToString() == "(17,0 12x6)" && arm.W == 24 && arm.H == 12 && reds == 72 && gutterClear,
                $"Selection check: arm from a PNG, trimmed: {(arm != null ? Px(arm, page).ToString() : "missing")} W {arm?.W} H {arm?.H}, {reds}/72 red on the page, gutter clear {gutterClear}" + Errors(err));

                        err = KanimStudio.AddSymbol("wide", 300, 8);
            yield return null;
            Read(out b, out a, out page);
            KanimModel.SymbolFrame wide = b != null ? KanimCreate.Find(b, "wide")?.Frames[0] : null;
            body = b != null ? KanimCreate.Find(b, "body")?.Frames[0] : null;
            arm = b != null ? KanimCreate.Find(b, "arm")?.Frames[0] : null;
            reds = arm != null ? Count(page, Px(arm, page), Red) : 0;
            Check(err == null && wide != null && page != null && body != null && arm != null && page.W == 512 && page.H == 256 && Px(wide, page).ToString() == "(30,0 300x8)"
                    && Px(body, page).ToString() == "(0,0 16x16)" && Px(arm, page).ToString() == "(17,0 12x6)" && reds == 72 && body.U2 == 16f / 512 && arm.U1 == 17f / 512,
                $"Selection check: wide grows the page to {page?.W}x{page?.H}: wide {(wide != null ? Px(wide, page).ToString() : "missing")}, body {(body != null ? Px(body, page).ToString() : "?")} u2 {body?.U2}, arm {(arm != null ? Px(arm, page).ToString() : "?")} u1 {arm?.U1}, {reds}/72 red kept" + Errors(err));

                        err = KanimStudio.AddSymbolFrame("arm", 4, 4);
            yield return null;
            Read(out b, out a, out page);
            int armFrames = b != null ? KanimCreate.Find(b, "arm")?.Frames.Count ?? 0 : 0;
            Check(err == null && armFrames == 2, $"Selection check: arm has {armFrames} frames (want 2)" + Errors(err));

            // E1
            string e1 = KanimStudio.AddElement(Bank, 0, "body", 0);
            string e2 = KanimStudio.AddElement(Bank, 0, "arm", 0);
            string e3 = null;
            for (int i = 1; i <= 4 && e3 == null; i++)
                e3 = KanimStudio.InsertFrame(Bank, i, 0);
            for (int i = 0; i < 5; i++)
                yield return null;
            Read(out b, out a, out page);
            KanimModel.Bank idle = a?.Banks.FirstOrDefault(x => x.Name == Bank);
            KBatchedAnimController p = KanimStudio.Preview;
            int live = p != null && p.CurrentAnim != null ? p.CurrentAnim.numFrames : -1;
            Check(e1 == null && e2 == null && e3 == null && idle != null && idle.Frames.Count == 5 && idle.Frames.All(f => f.Elements.Count == 2) && live == 5,
                $"E1 idle has {idle?.Frames.Count} frames of {string.Join("/", idle?.Frames.Select(f => f.Elements.Count) ?? new int[0])} elements, the preview plays {live} (want 5 x 2, 5)" + Errors(e1, e2, e3));
            int armAt = idle != null ? idle.Frames[0].Elements.FindIndex(e => e.Symbol == KanimModel.Hash("arm")) : -1;
            int bodyAt = idle != null ? idle.Frames[0].Elements.FindIndex(e => e.Symbol == KanimModel.Hash("body")) : -1;
            if (p == null || armAt < 0 || bodyAt < 0)
            {
                Finish();
                yield break;
            }

            // E2
            KanimScrub.Hold(p);
            KanimScrub.SetFrame(4);
            yield return null;
            err = KanimEdit.SetElementTransform(p, armAt, new Matrix2x3(0f, -1f, 40f, 1f, 0f, 20f));
            yield return null;
            Read(out b, out a, out page);
            KanimModel.Element posed = a?.Banks.First(x => x.Name == Bank).Frames[4].Elements[armAt];
            Check(err == null && posed != null && posed.M00 == 0f && posed.M10 == 1f && posed.M01 == -1f && posed.M11 == 0f && posed.M02 == 40f && posed.M12 == 20f,
                $"E2 frame 4's arm posed through the L3 edit: m=({posed?.M00},{posed?.M10},{posed?.M01},{posed?.M11},{posed?.M02},{posed?.M12})" + Errors(err));

                        string k0 = KanimStudio.ToggleKey(Bank, 0);
            string k4 = KanimStudio.ToggleKey(Bank, 4);
            KanimInterp.Keys keys = null;
            string why = File.Exists(sidecar) ? KanimInterp.Read(File.ReadAllText(sidecar), out keys) : "no sidecar " + sidecar;
            if (why != null) keys = null;
            List<int> marked = keys?.Of(Bank);
            Check(k0 == null && k4 == null && why == null && marked != null && marked.SequenceEqual(new[] { 0, 4 }),
                $"K1 keys of {Bank} in {sidecar}: [{(marked != null ? string.Join(", ", marked) : "")}] (want 0, 4)" + Errors(k0, k4, why));

                        KanimModel.Element bodyBefore = a?.Banks.First(x => x.Name == Bank).Frames[2].Elements[bodyAt];
            err = KanimStudio.Bake(Bank);
            yield return null;
            Read(out b, out a, out page);
            KanimModel.Element mid = a?.Banks.First(x => x.Name == Bank).Frames[2].Elements[armAt];
            KanimModel.Element bodyMid = a?.Banks.First(x => x.Name == Bank).Frames[2].Elements[bodyAt];
            float c45 = (float)Math.Cos(Math.PI / 4), s45 = (float)Math.Sin(Math.PI / 4);
            bool turned = mid != null && Near(mid.M00, c45) && Near(mid.M10, s45) && Near(mid.M01, -s45) && Near(mid.M11, c45) && Near(mid.M02, 20f) && Near(mid.M12, 10f);
            bool bodySame = bodyMid != null && bodyBefore != null && SameElement(bodyMid, bodyBefore);
            Check(err == null && (KanimStudio.Last ?? "").Contains("baked 3 frame(s)") && turned && bodySame,
                $"K2 bake: '{KanimStudio.Last}'; frame 2 arm m=({mid?.M00:F4},{mid?.M10:F4},{mid?.M01:F4},{mid?.M11:F4},{mid?.M02:F3},{mid?.M12:F3}) want 45 degrees at (20, 10); body unchanged {bodySame}" + Errors(err));

                        KanimScrub.SetFrame(2);
            yield return null;
            p = KanimStudio.Preview;
            bool shown = KanimEdit.TryGetElement(p, armAt, out Matrix2x3 lm);
            Check(shown && Near(lm.m00, c45) && Near(lm.m10, s45) && Near(lm.m01, -s45) && Near(lm.m11, c45) && Near(lm.m02, 20f) && Near(lm.m12, 10f),
                $"K3 the live preview on frame {KanimScrub.Frame} shows m=({lm.m00:F4},{lm.m10:F4},{lm.m01:F4},{lm.m11:F4},{lm.m02:F3},{lm.m12:F3})");
            KanimScrub.Release();

                        string bp = Path.Combine(folder, kname + "_build.bytes"), ap = Path.Combine(folder, kname + "_anim.bytes");
            byte[] bb = File.ReadAllBytes(bp), ab = File.ReadAllBytes(ap);
            string rb = KanimModel.ReadBuild(bb, out KanimModel.Build b2), ra = KanimModel.ReadAnim(ab, out KanimModel.Anim a2);
            bool equal = rb == null && ra == null && KanimModel.WriteBuild(b2).SequenceEqual(bb) && KanimModel.WriteAnim(a2).SequenceEqual(ab);
            KAnimFileData gd = Assets.GetAnim(kname + "_kanim")?.GetData();
            int gameSymbols = gd?.build?.symbols.Length ?? -1, gameAnims = gd?.animCount ?? -1, gameFrames = gd != null && gd.animCount > 0 ? gd.GetAnim(0).numFrames : -1;
            Check(equal && gameSymbols == 3 && gameAnims == 1 && gameFrames == 5,
                $"Files parse and write back byte-equal ({equal}); the game has {gameSymbols} symbols, {gameAnims} bank(s), {gameFrames} frames (want 3, 1, 5)" + Errors(rb, ra));

            // F1
            string again = KanimStudio.Create(modRoot, kname, Bank);
            string nb = KanimStudio.NewBank("one", 2);
            byte[] beforeRefusal = File.ReadAllBytes(ap);
            string noKeys = KanimStudio.Bake("one");
            bool unchanged = File.ReadAllBytes(ap).SequenceEqual(beforeRefusal);
            string rm = KanimStudio.RemoveBank("one");
            KanimStudio.PreviewBank = Bank;
            Check(again != null && nb == null && noKeys != null && noKeys.Contains("needs two keys") && unchanged && rm == null,
                $"F1 refusals: same name '{again}', bake of bank one '{noKeys}', file unchanged {unchanged}" + Errors(nb, rm));
            yield return null;

            // O1-O4
            yield return StartCoroutine(Override());

            Finish();
        }

        private IEnumerator Override()
        {
            // The screenshot needs the building on the active world: SnapTo never changes world and
            // ConstrainToWorld clamps the camera to the active one (CameraController); a
            // lander start has no Headquarters, and its first building was a Rocket Platform the camera
            // could not reach (a black screenshot).
            int active = ClusterManager.Instance.activeWorldId;
            BuildingComplete pick = Components.BuildingCompletes.Items.FirstOrDefault(x => x != null && x.Def.PrefabID == "Headquarters" && Usable(x) && x.GetMyWorldId() == active)
                ?? Components.BuildingCompletes.Items.FirstOrDefault(x => x != null && Usable(x) && x.GetMyWorldId() == active)
                ?? Components.BuildingCompletes.Items.FirstOrDefault(x => x != null && Usable(x));
            string where = "";
            if (pick != null)
            {
                int cell = Grid.PosToCell(pick.gameObject);
                where = $" on world {pick.GetMyWorldId()} (active {active}), cell visible {(Grid.IsValidCell(cell) ? Grid.Visible[cell] : -1)}";
            }
            if (!Check(pick != null, $"O0 a building to override: {(pick != null ? pick.name + where : "none in the save")}"))
                yield break;
            GameObject go = pick.gameObject;
            KBatchedAnimController c = go.GetComponent<KBatchedAnimController>();
            string[] ownFiles = c.AnimFiles.Select(f => f.name).ToArray();
            string ownAnim = c.CurrentAnim?.name;

            string err = KanimStudio.OverrideBuilding(go);
            yield return null;
            KAnimFile studio = Assets.GetAnim(kname + "_kanim");
            Check(err == null && c.AnimFiles.Length == 1 && c.AnimFiles[0] == studio && c.CurrentAnim?.name == Bank && KanimStudio.OverrideOf(go) != null,
                $"O1 {go.name} shows {kname}: files [{string.Join(", ", c.AnimFiles.Select(f => f.name))}], anim {c.CurrentAnim?.name} (was [{string.Join(", ", ownFiles)}], {ownAnim})" + Errors(err));

            CameraController.Instance.SnapTo(go.transform.GetPosition(), 6f);
            for (int i = 0; i < 60; i++)
                yield return null;
            StudioOverride o = KanimStudio.OverrideOf(go);
            Check(c.CurrentAnim?.name == Bank && !c.IsStopped(), $"O2 60 frames later it plays {c.CurrentAnim?.name}, stopped {c.IsStopped()}, replays {o?.Replays}");
            DismissDialogs();
            for (int i = 0; i < 5; i++)
                yield return null;
            string shot = Path.Combine(Util.RootFolder(), "kaniml5-override.png");
            LiveLog.Write($"KANIML5 {LiveLog.Screenshot(shot)}: {go.name} showing {kname} bank {Bank} (body, arm turning 0 -> 90 degrees over 5 frames)");
            for (int i = 0; i < 5; i++)
                yield return null;

            err = KanimStudio.ToggleKey(Bank, 2);
            string err2 = KanimStudio.ToggleKey(Bank, 2);
            yield return null;
            KAnimFile now = Assets.GetAnim(kname + "_kanim");
            Check(err == null && err2 == null && now != studio && c.AnimFiles.Length == 1 && c.AnimFiles[0] == now && c.CurrentAnim?.name == Bank,
                $"O3 two studio saves while it shows: new generation {now != studio}, the building holds it {c.AnimFiles.Length == 1 && c.AnimFiles[0] == now}, anim {c.CurrentAnim?.name}" + Errors(err, err2));

            err = KanimStudio.RestoreBuilding(go);
            yield return null;
            string[] back = c.AnimFiles.Select(f => f.name).ToArray();
            Check(err == null && back.SequenceEqual(ownFiles) && (ownAnim == null || c.CurrentAnim?.name == ownAnim) && KanimStudio.OverrideOf(go) == null && KanimStudio.Overrides == 0,
                $"O4 restored: files [{string.Join(", ", back)}], anim {c.CurrentAnim?.name} (want {ownAnim}), override gone {KanimStudio.OverrideOf(go) == null}" + Errors(err));
        }

        private static bool Usable(BuildingComplete x)
        {
            KBatchedAnimController c = x.GetComponent<KBatchedAnimController>();
            return c != null && c.batchGroupID.IsValid && c.AnimFiles != null && c.AnimFiles.Length > 0 && !x.Def.isKAnimTile;
        }

        // A 20x10 RGBA PNG, clear except a 12x6 red block at (4, 2) from the top-left.
        private static byte[] ArmPng()
        {
            const int w = 20, h = 10;
            var px = new Color32[w * h];
            for (int y = 2; y < 8; y++)
                for (int x = 4; x < 16; x++)
                    px[(h - 1 - y) * w + x] = Red;  // Unity rows run from the bottom
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            try
            {
                tex.SetPixels32(px);
                tex.Apply(false);
                return KanimPaint.EncodeToPNG(tex);
            }
            finally { Destroy(tex); }
        }

        private void Read(out KanimModel.Build b, out KanimModel.Anim a, out KanimAtlas.Page page)
        {
            b = null; a = null; page = null;
            try
            {
                KanimModel.ReadBuild(File.ReadAllBytes(Path.Combine(folder, kname + "_build.bytes")), out b);
                KanimModel.ReadAnim(File.ReadAllBytes(Path.Combine(folder, kname + "_anim.bytes")), out a);
                Texture2D tex = KanimPaint.Decode(File.ReadAllBytes(Path.Combine(folder, kname + "_0.png")));
                if (tex == null) return;
                Color32[] px = tex.GetPixels32();
                page = new KanimAtlas.Page(tex.width, tex.height);
                for (int y = 0; y < tex.height; y++)
                    for (int x = 0; x < tex.width; x++)
                    {
                        Color32 c = px[(tex.height - 1 - y) * tex.width + x];
                        int k = (y * tex.width + x) * 4;
                        page.Rgba[k] = c.r; page.Rgba[k + 1] = c.g; page.Rgba[k + 2] = c.b; page.Rgba[k + 3] = c.a;
                    }
                Destroy(tex);
            }
            catch (Exception ex)
            {
                LiveLog.Write("KANIML5 read failed: " + ex.Message);
            }
        }

        private static KanimAtlas.Rect Px(KanimModel.SymbolFrame f, KanimAtlas.Page page) =>
            f != null && page != null ? KanimAtlas.PixelRect(f, page.W, page.H) : default;

        private static int Count(KanimAtlas.Page page, KanimAtlas.Rect r, Color32 want)
        {
            int n = 0;
            for (int y = r.Y; y < r.Y + r.H; y++)
                for (int x = r.X; x < r.X + r.W; x++)
                {
                    int k = (y * page.W + x) * 4;
                    if (page.Rgba[k] == want.r && page.Rgba[k + 1] == want.g && page.Rgba[k + 2] == want.b && page.Rgba[k + 3] == want.a) n++;
                }
            return n;
        }

        private static bool Near(float a, float b) => Math.Abs(a - b) < 1e-4f;

        private static bool SameElement(KanimModel.Element x, KanimModel.Element y) =>
            x.Symbol == y.Symbol && x.Frame == y.Frame && x.Folder == y.Folder && x.Flags == y.Flags && x.A == y.A && x.B == y.B && x.G == y.G && x.R == y.R
            && x.M00 == y.M00 && x.M10 == y.M10 && x.M01 == y.M01 && x.M11 == y.M11 && x.M02 == y.M02 && x.M12 == y.M12 && x.Order == y.Order;

        // The save's "mod differences" notice covers the world (as in the live reload checks): press its OK button.
        private static void DismissDialogs()
        {
            var okField = typeof(ConfirmDialogScreen).GetField("confirmButton", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            int dismissed = 0;
            foreach (ConfirmDialogScreen dialog in FindObjectsOfType<ConfirmDialogScreen>())
            {
                KButton ok = (okField?.GetValue(dialog) as GameObject)?.GetComponent<KButton>();
                if (ok == null) continue;
                ok.SignalClick(KKeyCode.Mouse0);
                dismissed++;
            }
            LiveLog.Write($"KANIML5 dialogs dismissed before the screenshot: {dismissed}");
        }

        private static string Errors(params string[] errs)
        {
            string s = "";
            foreach (string e in errs)
                if (e != null) s += ": " + e;
            return s;
        }

        private void Finish()
        {
            KanimScrub.Release();
            int restored = KanimStudio.RestoreAll();
            if (KanimStudio.Preview != null)
                Util.KDestroyGameObject(KanimStudio.Preview.gameObject);
            KanimStudio.Close();
            try
            {
                if (folder != null && Directory.Exists(folder)) Directory.Delete(folder, true);
                if (sidecar != null && File.Exists(sidecar)) File.Delete(sidecar);
                string keysDir = sidecar != null ? Path.GetDirectoryName(sidecar) : null;
                if (keysDir != null && Directory.Exists(keysDir) && !Directory.EnumerateFileSystemEntries(keysDir).Any()) Directory.Delete(keysDir);
            }
            catch (Exception ex)
            {
                LiveLog.Write("KANIML5 cleanup threw " + ex.Message);
            }
            if (folder != null)
                Check(KanimStudio.Overrides == 0 && !Directory.Exists(folder) && !File.Exists(sidecar),
                    $"C1 cleanup: {restored} override(s) restored at the end, {KanimStudio.Overrides} left, folder gone {!Directory.Exists(folder)}, sidecar gone {!File.Exists(sidecar)}");
            Verdict();
        }

        private bool Check(bool ok, string what)
        {
            if (ok) pass++; else fail++;
            LiveLog.Write("KANIML5 " + (ok ? "PASS -- " : "FAIL -- ") + what);
            return ok;
        }

        private void Verdict()
        {
            string line = $"RIG-VERDICT rig=KANIML5 outcome={(fail == 0 && pass > 0 ? "PASS" : "FAIL")} pass={pass} fail={fail} simsec=0";
            LiveLog.Write(line);
            Debug.Log(line);
        }
    }
}
