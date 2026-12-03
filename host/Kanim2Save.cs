using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace OniLiveDev
{
    /// <summary>
    /// Saves studio edits to kanim2 documents. Tools patch a copy of the loaded animation or build bytes;
    /// Kanim2Edit.ApplyText applies those fields to the document, which is backed up and saved before
    /// Kanim2Loader.ReloadNow swaps generations. Reflection calls use only strings and byte arrays,
    /// so no framework types appear in signatures. When the required framework APIs are absent,
    /// ordinary kanims retain the binary-file save path.
    /// </summary>
    internal static class Kanim2Save
    {
        private static bool probed;
        private static MethodInfo sourceFile, reloadNow, applyText, pageOf, packFrameSource;

        private static bool Probe()
        {
            if (probed) return sourceFile != null && reloadNow != null && applyText != null;
            probed = true;
            try
            {
                Assembly fw = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "OniFramework");
                Assembly lib = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "OniFramework.Library");
                Type loader = fw?.GetType("OniFramework.Kanim2.Kanim2Loader");
                Type edit = lib?.GetType("OniFramework.Kanim2.Kanim2Edit");
                sourceFile = loader?.GetMethod("SourceFile", new[] { typeof(string) });
                reloadNow = loader?.GetMethod("ReloadNow", new[] { typeof(string), typeof(string).MakeByRefType() });
                applyText = edit?.GetMethod("ApplyText");
                pageOf = edit?.GetMethod("PageOf");
                // optional; without it paint on an atlas: pack file stays refused.
                packFrameSource = loader?.GetMethod("PackFrameSource");
                LiveLog.Write("LIVEDEV-KANIM2-SAVE " + (sourceFile != null && reloadNow != null && applyText != null
                    ? "on (Kanim2Loader.SourceFile/ReloadNow + Kanim2Edit.ApplyText)"
                    : "off: " + (fw == null ? "no OniFramework" : lib == null ? "no OniFramework.Library" : "fw below 0.165 or Library below 1.46") + "; kanims save as .bytes"));
            }
            catch (Exception ex)
            {
                sourceFile = reloadNow = applyText = pageOf = packFrameSource = null;
                LiveLog.Write("LIVEDEV-KANIM2-SAVE off: probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            return sourceFile != null && reloadNow != null && applyText != null;
        }

        /// <summary>The kanim2 file holding kanim <paramref name="name"/> (KanimEdit.BaseName form), or null for a classic
        /// kanim or when the framework is absent.</summary>
        internal static string SourceOf(string name)
        {
            if (string.IsNullOrEmpty(name) || !Probe()) return null;
            try { return sourceFile.Invoke(null, new object[] { name }) as string; }
            catch (Exception ex)
            {
                LiveLog.Write("LIVEDEV-KANIM2-SAVE SourceFile(" + name + ") threw: " + (ex.InnerException ?? ex).Message);
                return null;
            }
        }

        /// <summary>The folder of the kanim2 file holding <paramref name="name"/>, or null.</summary>
        internal static string FolderOf(string name)
        {
            string file = SourceOf(name);
            return file != null ? Path.GetDirectoryName(file) : null;
        }

        /// <summary>True when <paramref name="folder"/> is where the kanim2 file holding <paramref name="name"/> lives
        /// (KanimEdit.Save then saves through <see cref="Save"/>).</summary>
        internal static bool Holds(string name, string folder)
        {
            // After adoption, even a pre-existing canvas/paint target's classic folder has lost authority.
            return SourceOf(name) != null;
        }

        /// <summary>The page file of page <paramref name="page"/> of the kanim2 file holding <paramref name="name"/> (full
        /// path), or null with why. Only atlas: keep pages are files (an atlas: pack page is composed at load).</summary>
        internal static string PagePath(string name, int page, out string why)
        {
            why = null;
            string path = SourceOf(name);
            if (path == null || pageOf == null) { why = "the kanim2 file of " + name + " is no longer known to the framework"; return null; }
            try
            {
                var args = new object[] { File.ReadAllText(path), path.EndsWith(".json", StringComparison.OrdinalIgnoreCase), page, null };
                string rel = pageOf.Invoke(null, args) as string;
                if ((string)args[3] != "keep") { why = "paint on an atlas: pack kanim2 is not saved yet (its pages are packed at load from the frame images)"; return null; }
                if (rel == null) { why = $"page {page} is not in the pages: of {path}"; return null; }
                return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path), rel));
            }
            catch (Exception ex) { why = "cannot read the pages of " + path + ": " + (ex.InnerException ?? ex).Message; return null; }
        }

        /// <summary>Null when kanim <paramref name="name"/> may be painted (a classic kanim, or a kanim2 file with atlas:
        /// keep), else why not: checked before the paint target opens, so no strokes are made that cannot be saved.</summary>
        internal static string PaintRefusal(string name)
        {
            if (SourceOf(name) == null) return null;
            if (IsPack(name))
                return packFrameSource != null ? null
                    : "paint on an atlas: pack kanim2 needs the framework with Kanim2Loader.PackFrameSource (its pages are packed at load from the frame images)";
            return PagePath(name, 0, out string why) == null ? why : null;
        }

        /// <summary>True when kanim <paramref name="name"/> is held by an atlas: pack kanim2 file (its pages are composed
        /// at load from the frame images; paint saves into those images, <see cref="SavePackPaint"/>).</summary>
        internal static bool IsPack(string name)
        {
            string path = SourceOf(name);
            if (path == null || pageOf == null) return false;
            try
            {
                var args = new object[] { File.ReadAllText(path), path.EndsWith(".json", StringComparison.OrdinalIgnoreCase), 0, null };
                pageOf.Invoke(null, args);
                return (string)args[3] == "pack";
            }
            catch (Exception) { return false; }
        }

        private static readonly HashSet<int> synced = new HashSet<int>();

        /// <summary>a page of an atlas: pack kanim2 file is built on the GPU (fw Kanim2Loader.PageTexture, CopyTexture
        /// into a readable Texture2D), so its CPU copy, which GetPixels32 and the paint upload's Apply read, holds no art.
        /// Copies every mip level back from the GPU into the CPU copy once per page texture (no Apply: the GPU already
        /// has those pixels). A page of any other kanim is left alone.</summary>
        internal static void SyncCpuIfPack(string name, Texture2D page)
        {
            if (page == null || synced.Contains(page.GetInstanceID()) || !IsPack(name)) return;
            RenderTexture before = RenderTexture.active;
            try
            {
                for (int m = 0; m < page.mipmapCount; m++)
                {
                    int w = Math.Max(1, page.width >> m), h = Math.Max(1, page.height >> m);
                    var rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32);
                    rt.Create();
                    var tmp = new Texture2D(w, h, TextureFormat.ARGB32, false);
                    try
                    {
                        Graphics.CopyTexture(page, 0, m, rt, 0, 0);
                        RenderTexture.active = rt;
                        tmp.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                        page.SetPixels32(tmp.GetPixels32(), m);
                    }
                    finally
                    {
                        RenderTexture.active = before;
                        rt.Release();
                        UnityEngine.Object.Destroy(rt);
                        UnityEngine.Object.Destroy(tmp);
                    }
                }
                synced.Add(page.GetInstanceID());
                LiveLog.Write($"LIVEDEV-KANIM2-PAINT cpu copy of {name} page {page.width}x{page.height} read back from the GPU ({page.mipmapCount} mips)");
            }
            catch (Exception ex) { LiveLog.Write("LIVEDEV-KANIM2-PAINT GPU readback of " + name + " failed: " + ex.Message); }
            finally { RenderTexture.active = before; }
        }

        /// <summary>Texels the last <see cref="SavePackPaint"/> wrote into frame images (0: none changed).</summary>
        internal static int LastPackTexels;

        /// <summary>saves the paint on an atlas: pack page into the frame images it was packed from. Every symbol frame
        /// of the painted kanim drawn from the painted rect (the packer gives identical frames one rect, so each of them
        /// shows the paint) is mapped by fw Kanim2Loader.PackFrameSource to its image and region; the region's texels are
        /// taken from the working copy and each image that changed is written (backup first). The kanim2 text is never
        /// touched. Null on success with <paramref name="line"/> the log line, else why nothing (or not all) was saved.</summary>
        internal static string SavePackPaint(KanimPaint.Target t, out string line)
        {
            line = null;
            if (packFrameSource == null) return "paint on an atlas: pack kanim2 needs the framework with Kanim2Loader.PackFrameSource";
            KBatchGroupData data = t.Controller != null ? KAnimBatchManager.Instance().GetBatchGroupData(t.Controller.batchGroupID) : null;
            KAnim.Build build = t.Anim?.animFile?.build;
            if (data == null || build?.symbols == null) return "the painted kanim's build is no longer loaded";
            var hits = new List<KeyValuePair<int, int>>();
            foreach (KAnim.Build.Symbol sym in build.symbols)
                for (int k = 0; k < sym.numFrames; k++)
                {
                    KAnim.Build.SymbolFrameInstance f = data.GetSymbolFrameInstance(sym.firstFrameIdx + k);
                    if (f.buildImageIdx < 0 || f.buildImageIdx >= data.textures.Count || data.textures[f.buildImageIdx] != t.Page) continue;
                    if (KanimPaint.RectOf(f, t.Page).Equals(t.Rect)) hits.Add(new KeyValuePair<int, int>(sym.hash.HashValue, k));
                }
            if (hits.Count == 0) return "no symbol frame of " + t.Name + " is drawn from the painted rect";
            var regions = new Dictionary<string, List<int[]>>(StringComparer.OrdinalIgnoreCase);
            foreach (var hit in hits)
            {
                var args = new object[] { t.Name, hit.Key, hit.Value, null, null, null };
                bool ok;
                try { ok = (bool)packFrameSource.Invoke(null, args); }
                catch (Exception ex) { return "Kanim2Loader.PackFrameSource threw: " + (ex.InnerException ?? ex).Message; }
                if (!ok) return "cannot map the painted rect to its frame image: " + args[5];
                int[] r = (int[])args[4];
                if (r[2] != t.Rect.width || r[3] != t.Rect.height)
                    return $"the frame image region {r[2]}x{r[3]} of {args[3]} is not the painted rect {t.Rect.width}x{t.Rect.height} (the file changed since it loaded?)";
                if (!regions.TryGetValue((string)args[3], out List<int[]> list)) regions[(string)args[3]] = list = new List<int[]>();
                if (!list.Any(x => x[0] == r[0] && x[1] == r[1])) list.Add(r);
            }
            int pw = t.Page.width;
            LastPackTexels = 0;
            var written = new List<string>();
            int texels = 0;
            foreach (var kv in regions)
            {
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                try
                {
                    if (!KanimReloader.LoadImage(tex, File.ReadAllBytes(kv.Key))) return "cannot decode " + kv.Key;
                    int fw = tex.width, fh = tex.height;
                    Color32[] px = tex.GetPixels32();
                    int changed = 0;
                    foreach (int[] r in kv.Value)
                    {
                        if (r[0] < 0 || r[1] < 0 || r[0] + r[2] > fw || r[1] + r[3] > fh) return $"region [{string.Join(", ", r)}] is outside {kv.Key} ({fw}x{fh})";
                        for (int j = 0; j < r[3]; j++)
                        {
                            int pr = t.Rect.yMax - 1 - j, fr = fh - 1 - (r[1] + j);
                            for (int i = 0; i < r[2]; i++)
                            {
                                Color32 a = t.Work[pr * pw + t.Rect.x + i];
                                int at = fr * fw + r[0] + i;
                                Color32 b = px[at];
                                if (a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a) continue;
                                px[at] = a;
                                changed++;
                            }
                        }
                    }
                    if (changed == 0) continue;
                    tex.SetPixels32(px);
                    byte[] png = KanimPaint.EncodeToPNG(tex);
                    string tmp = kv.Key + ".tmp";
                    KanimBackup.Before(kv.Key);
                    File.WriteAllBytes(tmp, png);
                    File.Copy(tmp, kv.Key, overwrite: true);
                    File.Delete(tmp);
                    written.Add(kv.Key);
                    texels += changed;
                }
                catch (Exception ex) { return "cannot save into " + kv.Key + ": " + ex.Message + (written.Count > 0 ? " (already saved: " + string.Join(", ", written.ToArray()) + ")" : ""); }
                finally { UnityEngine.Object.Destroy(tex); }
            }
            LastPackTexels = texels;
            line = $"LIVEDEV-KANIM-PAINT name={t.Name} page={t.PageIndex} pack=1 frames={hits.Count} texels={texels} saved={(written.Count == 0 ? "none (no texel changed)" : string.Join(";", written.ToArray()))}";
            return null;
        }

        /// <summary>Reloads the kanim2 file holding <paramref name="name"/> now (after a page save) and re-holds
        /// <paramref name="frame"/>. Null on success, else why.</summary>
        internal static string Reload(KBatchedAnimController c, string name, int frame)
        {
            string path = SourceOf(name);
            if (path == null) return "the kanim2 file of " + name + " is no longer known to the framework";
            var rargs = new object[] { path, null };
            bool ok;
            try { ok = (bool)reloadNow.Invoke(null, rargs); }
            catch (Exception ex) { return "saved, but Kanim2Loader.ReloadNow threw: " + (ex.InnerException ?? ex).Message; }
            if (!ok) return "saved, but the reload failed: " + rargs[1];
            if (c != null && KanimScrub.Holds(c)) KanimScrub.Rebind(c, frame);
            return null;
        }

        /// <summary>Saves an edit into the kanim2 file: <paramref name="bytes"/> is the patched copy of the loaded
        /// anim.bytes (<paramref name="anim"/> true) or build.bytes. Null on success, else why nothing was saved (or why
        /// the reload after the save failed).</summary>
        internal static string RecordExport(string name, string root)
        {
            if (!Probe()) return "KANIM2 framework unavailable";
            try
            {
                var method = sourceFile.DeclaringType.GetMethod("RecordStudioExport");
                return method == null ? "requires a newer OniFramework" : method.Invoke(null, new object[] { name, root }) as string;
            }
            catch (Exception ex) { return (ex.InnerException ?? ex).Message; }
        }

        internal static string Convert(string name, string root, string stage, List<KAnimFile> files)
        {
            if (!Probe()) return "KANIM2 framework unavailable";
            try
            {
                var method = sourceFile.DeclaringType.GetMethod("AdoptClassic");
                System.Action refresh = () => {
                    var defs = Assets.BuildingDefs.Where(d => d?.AnimFiles != null && d.AnimFiles.Any(f => f != null && KanimEdit.BaseName(f.name) == name)).ToList();
                    string why = KanimReloader.RefreshIcons(defs);
                    if (why != null && why.StartsWith("icons:", StringComparison.Ordinal)) throw new Exception(why);
                };
                return method == null ? "requires a newer OniFramework" : method.Invoke(null, new object[] { name, root, stage, files, refresh }) as string;
            }
            catch (Exception ex) { return (ex.InnerException ?? ex).Message; }
        }

        internal static string SaveCanvas(string name, KBatchedAnimController c, byte[] build, byte[] anim, byte[] png)
        {
            string path = SourceOf(name);
            KAnimFile file = Assets.GetAnim(name + "_kanim");
            if (path == null || file?.mod == null) return "KANIM2 source unavailable";
            var args = new object[] { File.ReadAllText(path), false, file.mod.build, file.mod.anim, build, anim, null, false, null };
            string why = applyText.Invoke(null, args) as string;
            if (why != null) return why;
            // Canvas projects currently edit one page; keep the original page name from the document.
            var doc = OniFramework.Kanim2.Kanim2Schema.Parse(File.ReadAllText(path), new List<OniFramework.Kanim2.Kanim2Diagnostic>());
            if (doc == null || doc.Pages.Count != 1) return "canvas save needs one keep page";
            string page = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path), doc.Pages[0]));
            KanimStudio.History.RecordKanim2(path, name, c);
            KanimStudio.History.RecordKanim2(page, name, c);
            byte[] oldText = File.ReadAllBytes(path), oldPng = File.ReadAllBytes(page);
            try
            {
                KanimBackup.Before(path); KanimBackup.Before(page);
                File.WriteAllText(path, (string)args[6]); File.WriteAllBytes(page, png);
                why = Reload(c, name, KanimScrub.Frame);
                if (why != null) { File.WriteAllBytes(path, oldText); File.WriteAllBytes(page, oldPng); Reload(c, name, KanimScrub.Frame); }
                return why;
            }
            catch (Exception ex) { File.WriteAllBytes(path, oldText); File.WriteAllBytes(page, oldPng); return ex.Message; }
        }

        internal static string Save(KBatchedAnimController c, string name, int frame, bool anim, byte[] bytes, string what)
        {
            string path = SourceOf(name);
            if (path == null) return "the kanim2 file of " + name + " is no longer known to the framework";
            KAnim.Anim held = c?.CurrentAnim;
            KAnimFile file = held == null ? null : c.AnimFiles?.FirstOrDefault(f => f != null && f.GetData() == held.animFile);
            if (file?.mod?.anim == null || file.mod.build == null) return "the held kanim has no loaded bytes to diff against";
            byte[] oldBuild = file.mod.build, oldAnim = file.mod.anim;
            byte[] newBuild = anim ? oldBuild : bytes, newAnim = anim ? bytes : oldAnim;
            bool json = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) { return "cannot read " + path + ": " + ex.Message; }

            var args = new object[] { text, json, oldBuild, oldAnim, newBuild, newAnim, null, false, null };
            string err;
            try { err = applyText.Invoke(null, args) as string; }
            catch (Exception ex) { return "Kanim2Edit.ApplyText threw: " + (ex.InnerException ?? ex).Message; }
            if (err != null)
            {
                LiveLog.Write($"LIVEDEV-KANIM-EDIT-REFUSED name={name} {what} kanim2={path}: {err.Replace('\n', ' ')}");
                return "kanim2 cannot save this edit: " + err.Split('\n')[0];
            }
            string newText = (string)args[6];
            bool canonical = (bool)args[7];
            string warnings = (string)args[8];

            string tmp = path + ".tmp";
            try
            {
                KanimStudio.History.RecordKanim2(path, name, c); // Ctrl+Z restores this text.
                KanimBackup.Before(path);
                File.WriteAllText(tmp, newText, new UTF8Encoding(false));
                File.Copy(tmp, path, overwrite: true);
                File.Delete(tmp);
            }
            catch (Exception ex) { return "cannot write " + path + ": " + ex.Message; }
            LiveLog.Write($"LIVEDEV-KANIM-EDIT name={name} {what} saved={path} kanim2=1 canonicalised={(canonical ? 0 : 1)}" +
                (warnings != null ? " warnings=" + warnings.Replace('\n', ' ') : ""));
            if (!canonical)
                LiveLog.Write($"LIVEDEV-KANIM2-WARN {path} was not in canonical form: this first studio save rewrote the whole file " +
                    "(comments and spelling dropped); the original is in livedev-bak");

            return Reload(c, name, frame);
        }
    }
}
