using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;
using OniFramework.Studio;

namespace OniLiveDev
{
    /// <summary>
    /// Kanim live reload supports pixel-only updates and whole-triplet replacements. The oni-dev CLI watches a
    /// mod's anim/assets/&lt;Name&gt;/, waits until the triplet is stable, copies it to
    /// staging/kanim/&lt;Name&gt;/&lt;gen&gt;/ and calls /livedev/kanim. Based on the game's own kanim loading:
    ///
    /// pixels only: both .bytes files are identical to the active generation's and every PNG keeps its
    ///   size. A mod kanim's textures are the Texture2D objects KMod.Mod.LoadAnimation made with
    ///   new Texture2D(2,2) + LoadImage; KBatchGroupData.AddTextures keeps those same objects and
    ///   KAnimBatch.AtlasList binds them by reference. So LoadImage on the same object, the loader's
    ///   own call, repaints every instance with no controller touched.
    ///
    /// anything else: a NEW generation. ModUtil.AddKAnimMod registers it under a unique name,
    ///   which (DontGroup) is also its batch group id; then the three steps of the private
    ///   KAnimGroupFile.Load that apply to a Default-render mod group run for that one group:
    ///   ParseBuildData, ParseAnimData, PostParse. KAnimBatchManager makes the group data on demand,
    ///   and KAnimBatchGroup is sized from it when the first controller registers. Live controllers
    ///   move over by SwapAnims, the call facades and artables use; controllers never loaded
    ///   (prefabs) and BuildingDef.AnimFiles get the new file by data write, and so does
    ///   Assets.AnimTable (<see cref="SetAnimTable"/>), so new spawns use it too. No Harmony, nothing
    ///   written into a batcher.
    ///
    /// A failed parse never touches a controller: the previous generation stays active.
    /// </summary>
    internal static class KanimReloader
    {
        // The one Klei private this path writes. A Klei rename breaks it here, loudly, and nowhere else.
        // Assets.AnimTable (Assembly-CSharp/Assets), updated without Assets.LoadAnims.
        private const string AnimTableField = "AnimTable";

        // Dev-only cap: textures of generations older than the previous one are destroyed only
        // when no controller/definition references them (a failed swap can retain old art). Group data
        // stays: KAnimBatchManager has no remove API, and it is small next to the atlas.
        private const int KeepGenerations = 2;

        private sealed class Entry
        {
            public string Name;
            public readonly List<KAnimFile> Generations = new List<KAnimFile>(); // [0] = the boot file, or a born kanim's first generation
            public int Freed;
            public bool Suspended, Retired;
            public KAnimFile Active => Generations.Count == 0 ? null : Generations[Generations.Count - 1];
        }

        private static readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private static string stagingRoot;

        // Keep the first generation as the boot-equivalent entry. Existing reload/revert paths
        // then find it normally; the first generation is never reclaimed by FreeOldTextures.
        internal static void TrackFirstLoad(string name, KAnimFile file)
        {
            var entry = new Entry { Name = name };
            entry.Generations.Add(file);
            entries[name] = entry;
        }


        internal static string BeginHandoff(string name, out List<KAnimFile> files)
        {
            files = null;
            if (!entries.TryGetValue(name, out Entry e) || e.Retired || e.Suspended) return "no available live studio chain";
            e.Suspended = true;
            files = e.Generations;
            return null;
        }

        internal static void EndHandoff(string name, bool committed)
        {
            if (!entries.TryGetValue(name, out Entry e)) return;
            e.Suspended = false; e.Retired = committed;
        }

        public static void Init(string staging)
        {
            stagingRoot = Path.Combine(staging, "kanim");
            Directory.CreateDirectory(stagingRoot);
        }

        /// <summary>The staged folder <see cref="Reload"/> reads for <paramref name="name"/> and <paramref name="gen"/>.</summary>
        public static string StageDir(string name, string gen) => Path.Combine(Path.Combine(stagingRoot, name), gen);

        private static bool SafeSegment(string s) =>
            !string.IsNullOrEmpty(s) && s != "." && s != ".." && s.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.');

        /// <summary>Loads the staged folder as the next generation of <paramref name="name"/>. With
        /// <paramref name="born"/> (a kanim made in this game launch), a name the game did not load at boot
        /// is allowed: its first generation has nothing to swap and is entered in Assets.AnimTable under
        /// <c>&lt;name&gt;_kanim</c>, so Assets.GetAnim and FXHelpers.CreateEffect find it. At the next boot
        /// the game loads the saved folder itself and this path is the ordinary one again.</summary>
        public static Json.Raw Reload(string name, string gen, bool fresh = false, bool born = false)
        {
            var sw = Stopwatch.StartNew();
            if (entries.TryGetValue(name ?? "", out Entry held) && (held.Suspended || held.Retired))
                return Verdict(name, gen, "REFUSED", "KANIM2 handoff: classic reload authority suspended or retired", held, sw);
            if (!SafeSegment(name) || !SafeSegment(gen))
                return Verdict(name ?? "?", gen, "REFUSED", "name and gen must be bare names (letters, digits, _ - .)", null, sw);
            string dir = Path.Combine(Path.Combine(stagingRoot, name), gen);
            if (!Directory.Exists(dir))
                return Verdict(name, gen, "REFUSED", "no staged folder " + dir, null, sw);

            if (!entries.TryGetValue(name, out Entry e))
            {
                KAnimFile boot = Assets.GetAnim(name + "_kanim");
                if (boot == null && !born)
                    return Verdict(name, gen, "REFUSED", "no loaded kanim '" + name + "_kanim' (a kanim the game did not load at boot loads only through the L5 studio, KanimStudio)", null, sw);
                // A game kanim (no mod bytes) swaps only for the studio (born), whose File > Copy from game >
                // Override the game's saved a mod copy under the game's name; KAnimGroupFile.AddAnimMod picks that
                // copy up at the next boot, and this swap shows it now.
                if (boot != null && boot.mod == null && !born)
                    return Verdict(name, gen, "REFUSED", "'" + name + "_kanim' is not a mod kanim; only a mod's own anim folder reloads", null, sw);
                e = new Entry { Name = name };
                if (boot != null) e.Generations.Add(boot);
                entries[name] = e;
            }

            // A studio-born file uses the same finalized publication path as registration.
            // Existing files continue through the unchanged pixel/swap paths below.
            if (e.Active == null)
            {
                string error = KanimFirstLoad.Load(name, dir);
                return error == null
                    ? Verdict(name, gen, "SWAPPED", null, entries[name], sw)
                    : Verdict(name, gen, "REFUSED", error, e, sw);
            }

            // Read the staged triplet exactly as KMod.Mod.LoadAnimation reads a folder.
            byte[] anim = null, build = null;
            var pngs = new List<byte[]>();
            try
            {
                foreach (FileInfo f in new DirectoryInfo(dir).GetFiles().OrderBy(f => f.Name, StringComparer.Ordinal))
                {
                    if (f.Name.StartsWith("._", StringComparison.Ordinal)) continue;
                    if (f.Extension == ".png") pngs.Add(File.ReadAllBytes(f.FullName));
                    else if (f.Extension == ".bytes")
                    {
                        string stem = Path.GetFileNameWithoutExtension(f.Name);
                        if (stem.EndsWith("_anim", StringComparison.Ordinal)) anim = File.ReadAllBytes(f.FullName);
                        else if (stem.EndsWith("_build", StringComparison.Ordinal)) build = File.ReadAllBytes(f.FullName);
                    }
                }
            }
            catch (Exception ex)
            {
                return Verdict(name, gen, "REFUSED", "cannot read " + dir + ": " + ex.Message, e, sw);
            }
            if (anim == null || build == null || pngs.Count == 0)
                return Verdict(name, gen, "REFUSED", "staged folder needs *_anim.bytes, *_build.bytes and at least one .png", e, sw);

            KAnimFile active = e.Active;
            if (!fresh && active?.mod != null && SameBytes(anim, active.mod.anim) && SameBytes(build, active.mod.build) && pngs.Count == active.mod.textures.Count)
            {
                string l0 = TryPixels(active, pngs);
                if (l0 == null)
                    return Verdict(name, gen, "PIXELS", null, e, sw, ("textures", pngs.Count), ("texture_ids", active.mod.textures.Select(t => t.GetInstanceID()).ToList()));
                LiveLog.Write($"LIVEDEV-KANIM name={name} gen={gen} pixels-only refused ({l0}); reloading as a new generation");
            }
            return NewGeneration(e, gen, anim, build, pngs, sw);
        }

        /// <summary>Reloads pixels in place. Null on success; otherwise requests a new generation without writing.</summary>
        private static string TryPixels(KAnimFile active, List<byte[]> pngs)
        {
            var decoded = new List<Texture2D>();
            try
            {
                for (int i = 0; i < pngs.Count; i++)
                {
                    var probe = new Texture2D(2, 2);
                    decoded.Add(probe);
                    if (!LoadImage(probe, pngs[i])) return $"png {i} does not decode";
                    Texture2D live = active.mod.textures[i];
                    if (live == null) return $"texture {i} is gone";
                    if (probe.width != live.width || probe.height != live.height)
                        return $"png {i} is {probe.width}x{probe.height}, live page is {live.width}x{live.height}";
                }
                for (int i = 0; i < pngs.Count; i++)
                    LoadImage(active.mod.textures[i], pngs[i]);
                return null;
            }
            finally
            {
                foreach (Texture2D t in decoded) UnityEngine.Object.Destroy(t);
            }
        }

        /// <summary>register, parse, swap, repoint.</summary>
        private static Json.Raw NewGeneration(Entry e, string gen, byte[] anim, byte[] build, List<byte[]> pngs, Stopwatch sw)
        {
            KAnimFile old = e.Active;
            string fileName = $"{e.Name}_kanim_ld{e.Generations.Count}";
            var mod = new KAnimFile.Mod { anim = anim, build = build };
            foreach (byte[] png in pngs)
            {
                var t = new Texture2D(2, 2);
                LoadImage(t, png);
                mod.textures.Add(t);
            }

            KAnimFile next;
            KAnimFileData nextData;
            try
            {
                next = ModUtil.AddKAnimMod(fileName, mod);
                KAnimGroupFile.Group group = KAnimGroupFile.GetGroup(new HashedString(fileName));
                if (group == null || !group.animFiles.Contains(next))
                    throw new Exception("AddKAnimMod did not register group " + fileName);
                KBatchGroupData data = KAnimBatchManager.Instance().GetBatchGroupData(group.id);
                var hash = new HashedString(fileName);
                HashCache.Get().Add(hash.HashValue, fileName);
                nextData = KGlobalAnimParser.Get().GetFile(next);
                nextData.maxVisSymbolFrames = 0;
                nextData.batchTag = group.id;
                nextData.buildIndex = KGlobalAnimParser.ParseBuildData(data, hash, new FastReader(build), next.textureList);
                if (nextData.buildIndex < 0) throw new Exception("build.bytes rejected by the parser (version?)");
                KGlobalAnimParser.ParseAnimData(data, hash, new FastReader(anim), nextData);
                KGlobalAnimParser.PostParse(data);
                next.FinalizeLoading();
                if (nextData.build == null || nextData.animCount == 0) throw new Exception("parsed generation has no build or no banks");
            }
            catch (Exception ex)
            {
                foreach (Texture2D t in mod.textures) UnityEngine.Object.Destroy(t);
                return Verdict(e.Name, gen, "REFUSED", "parse failed, previous generation stays active: " + ex.Message, e, sw);
            }
            double parseMs = sw.Elapsed.TotalMilliseconds;

            // A born kanim's first generation (old == null) has nothing to diff or swap.
            KAnimFileData oldData = old?.GetData();
            var oldSymbols = old == null ? new HashSet<KAnimHashedString>() : new HashSet<KAnimHashedString>(oldData.build.symbols.Select(s => s.hash));
            var newSymbols = new HashSet<KAnimHashedString>(nextData.build.symbols.Select(s => s.hash));
            List<string> removedSymbols = oldSymbols.Where(h => !newSymbols.Contains(h)).Select(h => h.ToString()).ToList();
            List<string> addedSymbols = newSymbols.Where(h => !oldSymbols.Contains(h)).Select(h => h.ToString()).ToList();
            var oldBanks = old == null ? new List<string>() : Banks(oldData);
            var newBanks = Banks(nextData);
            List<string> removedBanks = oldBanks.Where(b => !newBanks.Contains(b)).ToList();
            string firstBank = Banks(nextData).First();

            // Controllers. Loaded ones swap; never-loaded ones (prefabs, pooled objects) get the
            // file by data write and load it themselves when they spawn.
            int swapped = 0, written = 0, redirected = 0, failed = 0;
            var lines = new List<string>();
            foreach (KBatchedAnimController c in old == null ? new KBatchedAnimController[0] : UnityEngine.Object.FindObjectsByType<KBatchedAnimController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                KAnimFile[] files = c.AnimFiles;
                if (files == null || Array.IndexOf(files, old) < 0) continue;
                KAnimFile[] repl = files.Select(f => f == old ? next : f).ToArray();
                try
                {
                    if (!c.batchGroupID.IsValid)
                    {
                        c.AnimFiles = repl;
                        written++;
                        continue;
                    }
                    string before = c.CurrentAnim?.name;
                    KAnim.PlayMode mode = c.GetMode();
                    c.SwapAnims(repl);
                    swapped++;
                    if (before != null && c.CurrentAnim == null)
                    {
                        c.Play(firstBank, mode);
                        redirected++;
                        if (lines.Count < 20) lines.Add($"{c.name}: bank '{before}' gone, playing '{firstBank}'");
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    if (lines.Count < 20) lines.Add($"{c.name}: swap threw {ex.GetType().Name}: {ex.Message}");
                }
            }

            int defs = 0;
            var iconDefs = new HashSet<BuildingDef>();
            foreach (BuildingDef def in old == null ? new List<BuildingDef>() : Assets.BuildingDefs)
            {
                if (def?.AnimFiles == null) continue;
                for (int i = 0; i < def.AnimFiles.Length; i++)
                    if (def.AnimFiles[i] == old) { def.AnimFiles[i] = next; defs++; iconDefs.Add(def); }
            }
            string icons = RefreshIcons(iconDefs);
            if (icons != null) lines.Add(icons);
            foreach (BuildingDef d in iconDefs)
            {
                int looped = KanimClones.Loop(d);
                if (looped >= 0) lines.Add($"{d.PrefabID}: first anim loops ({looped} placed restarted)");
            }
            string table = SetAnimTable(e.Name + "_kanim", next);

            e.Generations.Add(next);
            int freed = FreeOldTextures(e);

            foreach (string s in removedSymbols.Take(20)) lines.Add($"symbol '{s}' removed: overrides, tints, meters and trackers aimed at it go silent");
            foreach (string b in removedBanks.Take(20)) lines.Add($"bank '{b}' removed");
            foreach (string l in lines) LiveLog.Write($"LIVEDEV-KANIM name={e.Name} gen={gen} {l}");

            string result = failed > 0 ? "PARTIAL" : "SWAPPED";
            return Verdict(e.Name, gen, result, table, e, sw,
                ("file", fileName), ("parse_ms", Math.Round(parseMs, 2)),
                ("swapped", swapped), ("written", written), ("redirected", redirected), ("failed", failed), ("defs", defs),
                ("symbols_removed", removedSymbols), ("symbols_added", addedSymbols), ("banks_removed", removedBanks),
                ("freed_textures", freed), ("notes", lines));
        }

        /// <summary>the build menu
        /// keeps each building's icon in PlanBuildingToggle.sprite, taken once in Config (PlanBuildingToggle) from
        /// BuildingDef.GetUISprite, which caches per KAnimFile (Def.knownUISprites, Def). A new generation is a new
        /// KAnimFile, so GetUISprite on the repointed def cuts a fresh icon from the new "ui" symbol; this puts it on every
        /// built toggle of the defs given and redraws them. The old icon's texture is freed with its generation, so
        /// without this the button would draw a dead sprite. A line for the verdict notes, or null when none changed.</summary>
        public static string RefreshIcons(ICollection<BuildingDef> defs)
        {
            if (defs == null || defs.Count == 0 || PlanScreen.Instance == null) return null;
            try
            {
                const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var all = typeof(PlanScreen).GetField("allBuildingToggles", F)?.GetValue(PlanScreen.Instance) as Dictionary<string, PlanBuildingToggle>;
                if (all == null) return "icons: PlanScreen.allBuildingToggles not found";
                FieldInfo defField = typeof(PlanBuildingToggle).GetField("def", F), spriteField = typeof(PlanBuildingToggle).GetField("sprite", F);
                MethodInfo refresh = typeof(PlanBuildingToggle).GetMethod("RefreshDisplay", F, null, Type.EmptyTypes, null);
                int n = 0;
                foreach (PlanBuildingToggle t in all.Values)
                {
                    if (t == null || !(defField?.GetValue(t) is BuildingDef d) || !defs.Contains(d)) continue;
                    spriteField?.SetValue(t, d.GetUISprite());
                    refresh?.Invoke(t, null);
                    n++;
                }
                return n == 0 ? null : $"build menu icon redrawn on {n} button(s): " + string.Join(", ", defs.Select(d => d.PrefabID));
            }
            catch (Exception ex) { return "icons: refresh threw " + ex.GetType().Name + ": " + ex.Message; }
        }

        /// <summary>puts the game's boot file of <paramref name="name"/> back live, the
        /// way <see cref="NewGeneration"/> moved everything forward: loaded controllers swap, never-loaded ones and
        /// BuildingDef.AnimFiles get it by data write, Assets.AnimTable points at it. The boot file is appended as the
        /// newest generation, so the next reload's ld name stays unique. Null when nothing was swapped; a line otherwise.
        /// A kanim born in this game launch has no boot file: it stays until the next launch.</summary>
        public static string Revert(string name)
        {
            if (name != null && entries.TryGetValue(name, out Entry held) && (held.Suspended || held.Retired)) return "KANIM2 handoff: classic revert refused";
            if (name == null || !entries.TryGetValue(name, out Entry e) || e.Generations.Count == 0) return null;
            KAnimFile boot = e.Generations[0];
            if (boot.name != name + "_kanim") return name + " was made during this game launch: its art stays until the next launch";
            if (e.Active == boot) return null;
            var gens = new HashSet<KAnimFile>(e.Generations.Where(g => g != boot));
            int swapped = 0, written = 0, defs = 0;
            foreach (KBatchedAnimController c in UnityEngine.Object.FindObjectsByType<KBatchedAnimController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                KAnimFile[] files = c.AnimFiles;
                if (files == null || !files.Any(f => gens.Contains(f))) continue;
                KAnimFile[] repl = files.Select(f => gens.Contains(f) ? boot : f).ToArray();
                try
                {
                    if (!c.batchGroupID.IsValid) { c.AnimFiles = repl; written++; continue; }
                    string before = c.CurrentAnim?.name;
                    KAnim.PlayMode mode = c.GetMode();
                    c.SwapAnims(repl);
                    swapped++;
                    if (before != null && c.CurrentAnim == null) c.Play(Banks(boot.GetData()).First(), mode);
                }
                catch (Exception ex) { LiveLog.Write($"LIVEDEV-KANIM name={name} revert: {c.name}: swap threw {ex.GetType().Name}: {ex.Message}"); }
            }
            foreach (BuildingDef def in Assets.BuildingDefs)
            {
                if (def?.AnimFiles == null) continue;
                for (int i = 0; i < def.AnimFiles.Length; i++)
                    if (gens.Contains(def.AnimFiles[i])) { def.AnimFiles[i] = boot; defs++; }
            }
            string table = SetAnimTable(name + "_kanim", boot);
            e.Generations.Add(boot);
            string line = $"the game's own {name} art is back live ({swapped} swapped, {written} written, {defs} defs)" + (table != null ? "; " + table : "");
            LiveLog.Write("LIVEDEV-KANIM name=" + name + " revert: " + line);
            return line;
        }

        private static List<string> Banks(KAnimFileData d)
        {
            var list = new List<string>();
            for (int i = 0; i < d.animCount; i++) list.Add(d.GetAnim(i).name);
            return list;
        }

        /// <summary>
        /// Points Assets.GetAnim(key) at the new generation. Assets.AnimTable is private, so this is
        /// the one reflection write in the path, with its field name in one constant. Returns null,
        /// or a warning for the verdict (the swap itself still stands).
        /// </summary>
        private static string SetAnimTable(string key, KAnimFile file)
        {
            FieldInfo f = typeof(Assets).GetField(AnimTableField, BindingFlags.NonPublic | BindingFlags.Static);
            if (f?.GetValue(null) is Dictionary<HashedString, KAnimFile> table)
            {
                table[new HashedString(key)] = file;
                return null;
            }
            return $"Assets.{AnimTableField} not found as Dictionary<HashedString, KAnimFile> (Klei update?): live instances swapped, but new spawns through Assets.GetAnim get the old art";
        }

        /// <summary>Destroys the atlas textures of every generation older than the last KeepGenerations, never the boot file's.</summary>
        private static int FreeOldTextures(Entry e)
        {
            int freed = 0;
            var referenced = new HashSet<KAnimFile>();
            foreach (KBatchedAnimController controller in UnityEngine.Object.FindObjectsByType<KBatchedAnimController>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (controller.AnimFiles != null) referenced.UnionWith(controller.AnimFiles);
            // Assets.BuildingDefs (Assembly-CSharp/Assets): read only, protect prefab art too.
            foreach (BuildingDef def in Assets.BuildingDefs)
                if (def?.AnimFiles != null) referenced.UnionWith(def.AnimFiles);
            for (int i = 1; i < e.Generations.Count - KeepGenerations; i++)
            {
                KAnimFile g = e.Generations[i];
                if (g == e.Generations[0] || referenced.Contains(g)) continue; // boot/referenced generations stay alive
                if (g?.mod?.textures == null) continue;
                foreach (Texture2D t in g.mod.textures)
                    if (t != null) { UnityEngine.Object.Destroy(t); freed++; }
                g.mod.textures.Clear();
            }
            e.Freed += freed;
            return freed;
        }

        // ImageConversion.LoadImage lives in UnityEngine.ImageConversionModule, which is built against
        // netstandard 2.1 and so cannot be referenced from this net48 project; the game has it loaded.
        private static MethodInfo loadImage;

        internal static bool LoadImage(Texture2D tex, byte[] png)
        {
            if (loadImage == null)
            {
                Type t = Type.GetType("UnityEngine.ImageConversion, UnityEngine.ImageConversionModule", throwOnError: true);
                loadImage = t.GetMethod("LoadImage", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Texture2D), typeof(byte[]) }, null)
                            ?? throw new MissingMethodException("UnityEngine.ImageConversion", "LoadImage(Texture2D, byte[])");
            }
            return (bool)loadImage.Invoke(null, new object[] { tex, png });
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static Json.Raw Verdict(string name, string gen, string result, string reason, Entry e, Stopwatch sw, params (string, object)[] extra)
        {
            double ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2);
            int gens = e?.Generations.Count ?? 0;
            string line = $"LIVEDEV-KANIM-VERDICT name={name} gen={gen} result={result} generations={gens} freed={e?.Freed ?? 0} apply_ms={ms:F2}" +
                          (reason != null ? " reason=\"" + reason.Replace("\"", "'") + "\"" : "");
            LiveLog.Write(line);
            var fields = new List<(string, object)>
            {
                ("ok", result == "PIXELS" || result == "SWAPPED"),
                ("result", result),
                ("name", name),
                ("gen", gen),
                ("reason", reason),
                ("generations", gens),
                ("apply_ms", ms),
            };
            fields.AddRange(extra);
            fields.Add(("line", line));
            return Json.Obj(fields.ToArray());
        }
    }
}
