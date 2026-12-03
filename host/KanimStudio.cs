using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using UnityEngine;
using OniFramework.Studio;
using OniFramework.Kanim2;

namespace OniLiveDev
{
    /// <summary>
    /// The game side of kanim creation:
    /// make a kanim from nothing in a dev mod, add symbols (blank canvas or PNG), banks, frames and elements,
    /// mark keys and bake the frames between them, and preview it on a spawned effect.
    ///
    /// Every action reads the triplet from the mod's folder into KanimModel, changes the model, writes the
    /// whole triplet back and loads it as the next generation (KanimReloader, <c>born</c> for a kanim the game
    /// did not load at boot). No model is kept between actions, so the byte edits and the paint saves,
    /// which write the same files, never go stale against it. For the same reason an action refuses while
    /// paint strokes are unsaved (KanimPaint.Unsaved): the reload would show the disk page over them.
    ///
    /// One page (page 0, the first .png in ordinal order, as KanimPaint and Mod.LoadAnimation order pages);
    /// a symbol is always placed there. A removed symbol's pixels stay on the page as unused art.
    /// </summary>
    public static class KanimStudio
    {
        public static KanimClones.RegistrationResult Registration { get; private set; }
        public static string RegisteredRoot { get; private set; }
        public static string RegisterBuilding()
        {
            try
            {
                if (Name == null) return Done("no project open");
                if (Game.Instance == null) return Done("Register / Apply requires a running game");
                if (KanimPaint.Unsaved) return Done("save or undo paint strokes before Register / Apply");
                string file = Path.Combine(ModRoot, KanimClones.Dir, KanimClones.IdOf(Name) + ".txt");
                if (File.Exists(file))
                {
                    var lines = File.ReadAllLines(file).ToList();
                    string loopLine = "loop=" + string.Join(",", ResolveLoopInWorldBanks());
                    int loopIdx = lines.FindIndex(l => l.TrimStart().StartsWith("loop=", StringComparison.Ordinal));
                    bool same = loopIdx >= 0 && lines[loopIdx] == loopLine && lines.Count(l => l.TrimStart().StartsWith("loop=", StringComparison.Ordinal)) == 1;
                    if (!same)
                    {
                        KanimBackup.Before(file);
                        if (loopIdx >= 0)
                        {
                            lines[loopIdx] = loopLine;
                            for (int i = lines.Count - 1; i > loopIdx; i--)
                                if (lines[i].TrimStart().StartsWith("loop=", StringComparison.Ordinal)) lines.RemoveAt(i);
                        }
                        else lines.Add(loopLine);
                        File.WriteAllLines(file, lines);
                    }
                }
                // Use the shared parser, including category, tech and component schema.
                object[] args = { file, new KanimClones.Clone() };
                if (!(bool)AccessTools.Method(typeof(KanimClones), "ReadClone").Invoke(null, args))
                    return Done("choose a base building or Blank first");
                var clone = (KanimClones.Clone)args[1];
                RegisteredRoot = ModRoot;
                Registration = KanimClones.RegisterLive(clone);
                if (!Registration.Success)
                    return Done((Registration.Published ? "Partial publication; " : "Registration failed; ") + Registration.Message
                        + "; retry Register / Apply; if a new ID is required, Register as new building");
                string snapshot = KanimInstalled.Snapshot(ModRoot, Name);
                string code = Directory.Exists(Code.CodeClone.DirOf(ModRoot, clone.Id)) ? Code.CodeBuild.LoadLive(ModRoot, clone.Id) : null;
                string unlock = DebugHandler.InstantBuildMode || (Game.Instance != null && Game.Instance.SandboxModeActive)
                    ? "sandbox-debug" : Db.Get().TechItems.IsTechItemComplete(clone.Id) ? "researched" : "locked by " + (Registration.Registration.Tech ?? "unknown tech");
                string line = Registration.Message + " " + clone.Id + "; category " + Registration.Registration.Category + "; " + unlock + "; Place";
                if (snapshot != null) return Done(line + "; snapshot failed: " + snapshot + (code == null ? "" : "; code: " + code));
                if (code != null) return Done(line + "; code: " + code);
                return Ok(line);
            }
            catch (Exception ex) { return Done("registration: " + ex.GetBaseException().Message); }
        }

        public static string RegisterAsNewBuilding(string name)
        {
            if (Name == null) return Done("no project open");
            try
            {
                string file = Path.Combine(ModRoot, KanimClones.Dir, KanimClones.IdOf(Name) + ".txt");
                string[] lines = File.ReadAllLines(file);
                string oldRoot = ModRoot, oldId = KanimClones.IdOf(Name), oldName = Name;
                bool code = Directory.Exists(Code.CodeClone.DirOf(ModRoot, KanimClones.IdOf(Name)));
                if (!NameRule.IsMatch(name ?? "")) return Done("a kanim name is 1-48 of a-z, 0-9 and _");
                if (Assets.GetBuildingDef(KanimClones.IdOf(name)) != null) return Done("ID exists: choose another name");
                string why = SaveAs(name);
                if (why != null) return why;
                string target = Path.Combine(ModRoot, KanimClones.Dir, KanimClones.IdOf(Name) + ".txt");
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.WriteAllLines(target, lines.Select(l => l.StartsWith("kanim=", StringComparison.Ordinal) ? "kanim=" + Name : l));
                if (code)
                {
                    string source = Code.CodeClone.DirOf(oldRoot, oldId), dest = Code.CodeClone.DirOf(ModRoot, KanimClones.IdOf(Name));
                    foreach (string sourceFile in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
                    {
                        string relative = sourceFile.Substring(source.Length + 1);
                        if (relative.Split(Path.DirectorySeparatorChar).Any(x => x == "bin" || x == "obj")) continue;
                        string to = Path.Combine(dest, relative.Replace(oldId, KanimClones.IdOf(Name)));
                        Directory.CreateDirectory(Path.GetDirectoryName(to));
                        if (to.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || to.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                            File.WriteAllText(to, File.ReadAllText(sourceFile).Replace(oldId, KanimClones.IdOf(Name)).Replace(oldName + "_kanim", Name + "_kanim"));
                        else File.Copy(sourceFile, to, true);
                    }
                }
                string oldLogic = OniFramework.Studio.LogicGraphFiles.PathFor(file);
                if (File.Exists(oldLogic)) File.Copy(oldLogic, OniFramework.Studio.LogicGraphFiles.PathFor(target), true);
                return RegisterBuilding();
            }
            catch (Exception ex) { return Done("new building: " + ex.Message); }
        }

        public static string UninstallBuilding()
        {
            string root = Name != null ? ModRoot : RegisteredRoot;
            string id = Name != null ? KanimClones.IdOf(Name) : Registration?.Registration.Id;
            if (root == null || id == null) return Done("open or register the building to uninstall");
            string why = KanimInstalled.Uninstall(root, id);
            return why == null ? Ok("uninstalled snapshot; placed copies in saves will be lost") : Done("uninstall: " + why);
        }

        public static string PlaceBuilding()
        {
            var r = Registration;
            if (r == null || !r.Success || r.Definition == null || (Name != null && r.Registration.Id != KanimClones.IdOf(Name))) return Done("register successfully before Place");
            if (Game.Instance == null || PlanScreen.Instance == null) return Done("Place requires a running game");
            if (!DebugHandler.InstantBuildMode && !Game.Instance.SandboxModeActive && !Db.Get().TechItems.IsTechItemComplete(r.Definition.PrefabID))
                return Done("locked by " + r.Registration.Tech);
            try
            {
                KanimStudioMenu.Close();
                // PlanScreen.CopyBuildingOrder (PlanScreen) opens the category and invokes
                // OnSelectBuilding, which activates PrebuildTool and the game's material/build callbacks.
                // OnSelectBuilding on the already selected toggle is a deselect (PlanScreen -> CloseRecipe ->
                // DeactivateBuildTools :1144 -> SelectTool; KANIMREG launch 10 tooltrace), so a building picked in the
                // build menu before the studio opened would close instead of placing. SoftCloseRecipe (PlanScreen)
                // clears that selection without the tool-change close of the category panel.
                if (PlanScreen.Instance.SelectedBuildingGameObject != null) PlanScreen.Instance.SoftCloseRecipe();
                PlanScreen.Instance.CopyBuildingOrder(r.Definition, null);
                return Ok("selected " + r.Definition.PrefabID + " for placement");
            }
            catch (Exception ex) { return Done("Place: " + ex.Message); }
        }

        public const int DefaultPageSide = 256;
        private static readonly Regex NameRule = new Regex("^[a-z0-9_]{1,48}$");

        // KAnim.Anim.Frame's head flag. U59 has Frame.hasHead: an element of the frame is in layer head_anim
        // (KGlobalAnimParser.ParseAnimData). U60 (764025) replaced it with Frame.preventSpeech (KAnim): the
        // same head_anim test OR an element of symbol snapto_mouth at a frame other than 0 (KGlobalAnimParser).
        // The parser does not keep an element's layer, so on U60 a frame whose flag comes from snapto_mouth alone
        // cannot be told from one with a head_anim element too; such a frame counts as headed (the flag as stored).
        // A frame without the flag has no head_anim element on either build.
        private static readonly System.Reflection.FieldInfo FrameHeadField =
            typeof(KAnim.Anim.Frame).GetField("hasHead") ?? typeof(KAnim.Anim.Frame).GetField("preventSpeech");

        /// <summary>The frame has an element in layer head_anim (U59 Frame.hasHead, U60 Frame.preventSpeech).</summary>
        internal static bool FrameHasHead(KAnim.Anim.Frame f) => FrameHeadField != null && (bool)FrameHeadField.GetValue(f);

        public static string Name { get; private set; }
        public static string Folder { get; private set; }
        public static string ModRoot { get; private set; }
        public static KBatchedAnimController Preview { get; private set; }
        public static string PreviewBank;
        public static string Last;  // the last action's result line, for the panel

        private static int generation;
        private static readonly Dictionary<string, bool> loopInWorld = new Dictionary<string, bool>(StringComparer.Ordinal);

        /// <summary>Whether <paramref name="bank"/> loops in the world: its own flag when set, else inherited from
        /// the bank it links to (following the link chain). The inheritance is needed: a copied building plays its
        /// base's state banks, not idle (StorageController plays "on"), and those follow idle by link; a
        /// per-bank-only rule would leave a placed copy on a one-shot "on".</summary>
        public static bool GetLoopInWorld(string bank)
        {
            if (string.IsNullOrEmpty(bank)) return false;
            if (loopInWorld.TryGetValue(bank, out bool own)) return own;
            Dictionary<string, string> links = Links.Map();
            string cur = bank;
            var seen = new HashSet<string>(StringComparer.Ordinal) { cur };
            while (links.TryGetValue(cur, out string src) && !string.IsNullOrEmpty(src) && seen.Add(src))
            {
                if (loopInWorld.TryGetValue(src, out bool inherited)) return inherited;
                cur = src;
            }
            return false;
        }

        /// <summary>Sets the Loop in world flag for <paramref name="bank"/> in studio state.</summary>
        public static void SetLoopInWorld(string bank, bool value)
        {
            if (string.IsNullOrEmpty(bank)) return;
            loopInWorld[bank] = value;
        }

        private static List<string> ResolveLoopInWorldBanks()
        {
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            if (PeekCache.Get(out PeekCache.Doc pd) && pd.Anim?.Banks != null)
                foreach (KanimModel.Bank b in pd.Anim.Banks)
                    if (!string.IsNullOrEmpty(b.Name) && b.Name != PulseScratch) candidates.Add(b.Name);
            foreach (string b in loopInWorld.Keys)
                if (!string.IsNullOrEmpty(b) && b != PulseScratch) candidates.Add(b);
            foreach (var kv in Links.Map())
                if (!string.IsNullOrEmpty(kv.Key) && kv.Key != PulseScratch) candidates.Add(kv.Key);
            var resolved = new List<string>();
            foreach (string bank in candidates.OrderBy(x => x, StringComparer.Ordinal))
                if (GetLoopInWorld(bank)) resolved.Add(bank);
            return resolved;
        }

        private static void LoadLoopInWorldFromClone()
        {
            loopInWorld.Clear();
            if (Name == null || ModRoot == null) return;
            string file = Path.Combine(ModRoot, KanimClones.Dir, KanimClones.IdOf(Name) + ".txt");
            if (!File.Exists(file)) return;
            try
            {
                string line = File.ReadAllLines(file).Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("loop=", StringComparison.Ordinal));
                if (line == null) return;
                var listed = new HashSet<string>(
                    line.Substring(5).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0),
                    StringComparer.Ordinal);
                Dictionary<string, string> links = Links.Map();
                foreach (string bank in listed)
                {
                    if (links.TryGetValue(bank, out string src) && listed.Contains(src)) continue;
                    loopInWorld[bank] = true;
                }
                foreach (var kv in links)
                    if (!listed.Contains(kv.Key) && listed.Contains(kv.Value))
                        loopInWorld[kv.Key] = false;
            }
            catch (Exception ex) { LiveLog.Write("LIVEDEV-KANIM-STUDIO loop= read failed: " + ex.Message); }
        }

        internal sealed class Doc
        {
            public KanimModel.Build Build;
            public KanimModel.Anim Anim;
            public KanimAtlas.Page Page;
            public string BuildPath, AnimPath, PagePath;
            public KanimInterp.Keys Keys;
            public Dictionary<string, Links.Entry> Links;
            public string Note;     // what the action did beyond its name, for the result line
        }

        /// <summary>Active mods a kanim can be made in: dev and local installs (never a Steam download).</summary>
        public static List<KMod.Mod> Mods()
        {
            var list = new List<KMod.Mod>();
            foreach (KMod.Mod m in Global.Instance.modManager.mods)
                if (m.IsActive() && (m.IsDev || m.IsLocal) && Directory.Exists(m.ContentPath))
                    list.Add(m);
            return list;
        }

        /// <summary>LiveDev config <c>kanim_target_mod</c>: the staticID or folder name of the mod the studio
        /// works in, read from <c>config.json</c> next to OniLiveDev.dll, e.g. {"kanim_target_mod": "Mod3DynamicPlanet"}.
        /// Null when unset or not an active dev/local mod; then every such mod is offered.</summary>
        public static KMod.Mod TargetMod()
        {
            try
            {
                string cfg = Path.Combine(Path.GetDirectoryName(typeof(KanimStudio).Assembly.Location) ?? ".", "config.json");
                if (!File.Exists(cfg)) return null;
                Match m = Regex.Match(File.ReadAllText(cfg), "\"kanim_target_mod\"\\s*:\\s*\"([^\"]*)\"");
                if (!m.Success || m.Groups[1].Value.Length == 0) return null;
                string want = m.Groups[1].Value;
                foreach (KMod.Mod mod in Mods())
                    if (mod.staticID == want || Path.GetFileName(mod.ContentPath.TrimEnd('/', '\\')) == want)
                        return mod;
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>A kanim project the studio can load: a triplet folder &lt;mod&gt;/anim/assets/&lt;name&gt;/ and whether
        /// its keys sidecar &lt;mod&gt;/livedev-keys/&lt;name&gt;.keys.json exists.</summary>
        public struct Project
        {
            public string Mod, Name;
            public bool Keys;
        }

        /// <summary>The projects in the target mod (<see cref="TargetMod"/>), or in every dev/local mod when none is set,
        /// most recently written first.</summary>
        public static List<Project> Projects()
        {
            var list = new List<Project>();
            var when = new Dictionary<string, System.DateTime>();
            KMod.Mod target = TargetMod();
            foreach (KMod.Mod mod in target != null ? new List<KMod.Mod> { target } : Mods())
            {
                string assets = Path.Combine(Path.Combine(mod.ContentPath, "anim"), "assets");
                if (!Directory.Exists(assets)) continue;
                foreach (string dir in Directory.GetDirectories(assets))
                {
                    string name = Path.GetFileName(dir);
                    if (!File.Exists(Path.Combine(dir, name + "_build.bytes"))) continue;
                    when[mod.title + "/" + name] = Directory.GetFiles(dir).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(System.DateTime.MinValue).Max();
                    list.Add(new Project
                    {
                        Mod = mod.title, Name = name,
                        Keys = File.Exists(Path.Combine(Path.Combine(mod.ContentPath, KanimInterp.SidecarDir), name + ".keys.json")),
                    });
                }
            }
            // Most recently written first (the Load popup shows the top 14), then by mod and name.
            list.Sort((a, b) =>
            {
                int c = when[b.Mod + "/" + b.Name].CompareTo(when[a.Mod + "/" + a.Name]);
                return c != 0 ? c : string.CompareOrdinal(a.Mod + "/" + a.Name, b.Mod + "/" + b.Name);
            });
            return list;
        }

        // ------------------------------------------------------------ create / open

        /// <summary>A new kanim <paramref name="name"/> in <paramref name="modRoot"/>/anim/assets/: an empty build, one
        /// bank <paramref name="bank"/> of one empty frame and a blank <paramref name="side"/> x side page, loaded and
        /// shown on a preview at the camera.</summary>
        public static string Create(string modRoot, string name, string bank, int side = DefaultPageSide)
        {
            if (KanimPaint.Unsaved) return Done("save or undo the paint strokes first: studio actions reload from disk");
            if (!NameRule.IsMatch(name ?? "")) return Done("a kanim name is 1-48 of a-z, 0-9 and _");
            if (string.IsNullOrEmpty(bank)) return Done("a bank needs a name");
            if (modRoot == null || !Directory.Exists(modRoot)) return Done("no mod folder " + modRoot);
            side = KanimAtlas.Pow2(Math.Max(1, side));
            if (Assets.GetAnim(name + "_kanim") != null && KanimEdit.SourceFolder(name) == null)
                return Done($"'{name}_kanim' is already a game kanim: pick another name");
            string folder = Path.Combine(Path.Combine(Path.Combine(modRoot, "anim"), "assets"), name);
            if (Directory.Exists(folder)) return Done("already exists: " + folder + " (open it instead)");
            string why = KanimCreate.New(name, bank, out KanimModel.Build build, out KanimModel.Anim anim);
            if (why != null) return Done(why);
            Directory.CreateDirectory(folder);
            var d = new Doc
            {
                Build = build, Anim = anim, Page = new KanimAtlas.Page(side, side),
                BuildPath = Path.Combine(folder, name + "_build.bytes"),
                AnimPath = Path.Combine(folder, name + "_anim.bytes"),
                PagePath = Path.Combine(folder, name + "_0.png"),
                Keys = new KanimInterp.Keys { Kanim = name },
                Links = new Dictionary<string, Links.Entry>(StringComparer.Ordinal),
            };
            Name = name; Folder = folder; ModRoot = modRoot; PreviewBank = bank; Preview = null;
            loopInWorld.Clear();
            return Save(d, $"created {folder} ({side}x{side} page, bank {bank})");
        }

        /// <summary>Makes an existing mod kanim (its anim/*/&lt;name&gt;/ folder in an active mod) the studio's kanim.</summary>
        public static string Open(string name)
        {
            // Opening another kanim reloads the paint target from disk (KanimPaint.Begin): unsaved strokes would be lost.
            if (KanimPaint.Unsaved && name != Name) return Done("save (Ctrl+S) or undo the paint strokes first: opening " + name + " would drop them");
            string folder = Locate(name);
            if (folder == null) return Done("no project " + name + " and no anim/*/" + name + "/ folder in any active mod");
            string prevName = Name;
            Name = name; Folder = folder; ModRoot = Kanim2Save.Holds(name, folder) && SamePath(folder, Kanim2Save.FolderOf(name))
                ? Path.GetDirectoryName(Path.GetDirectoryName(folder)) : Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(folder)));
            Preview = null;
            string why = Load(out Doc d);
            if (why != null) { Name = Folder = ModRoot = null; return Done(why); }
            if (prevName != name) LoadLoopInWorldFromClone();
            PreviewBank = StartBank(d.Anim);
            // A project's working copy is not what the game loaded at boot: load it live (KanimReloader born).
            if (InProject()) return Save(d, $"opened project {name}: {d.Build.Symbols.Count} symbol(s), {d.Anim.Banks.Count} bank(s), page {d.Page.W}x{d.Page.H}");
            return Ok($"opened {folder}: {d.Build.Symbols.Count} symbol(s), {d.Anim.Banks.Count} bank(s), page {d.Page.W}x{d.Page.H}");
        }

        /// <summary>File > Save as...: the open kanim, as last saved, copied to a new project <paramref name="name"/> (build
        /// name, files, keys and livedev-defs sidecars renamed) and packed; it becomes the studio's kanim, the old one stays.</summary>
        public static string SaveAs(string name)
        {
            if (Name == null) return Done("no kanim open");
            if (KanimPaint.Unsaved) return Done("save (Ctrl+S) or undo the paint strokes first: Save as copies the saved files");
            if (!NameRule.IsMatch(name ?? "")) return Done("a kanim name is 1-48 of a-z, 0-9 and _");
            if (name == Name) return Done("that is this kanim's own name: Save (Ctrl+S) writes it");
            if (Assets.GetAnim(name + "_kanim") != null && Locate(name) == null)
                return Done($"'{name}_kanim' is already a game kanim: pick another name");
            if (File.Exists(ProjectFile(name))) return Done($"a project {name} exists already: pick another name");
            string root = WorkRoot(name);
            string folder = Path.Combine(Path.Combine(Path.Combine(root, "anim"), "assets"), name);
            string why = Load(out Doc d);
            if (why != null) return Done(why);
            string from = Name, fromRoot = ModRoot, bank = PreviewBank;
            try
            {
                Aside(name);
                Directory.CreateDirectory(folder);
                // The sidecars under the new name: ports, layer sets, masks, linework (livedev-defs/<name>.*) and icon mode (livedev-keys/<name>.icon);
                // keys and links are staged on d and written under the new name by Save below.
                string prefix = "livedev-defs/" + from + ".";
                foreach (string r in ProjectEntries(fromRoot, from))
                    if (r.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        string to = Path.Combine(root, "livedev-defs/" + name + "." + r.Substring(prefix.Length));
                        Directory.CreateDirectory(Path.GetDirectoryName(to));
                        File.Copy(Path.Combine(fromRoot, r), to, overwrite: true);
                    }
                string fromIcon = Icon.PathOf(fromRoot, from);
                if (fromIcon != null && File.Exists(fromIcon))
                {
                    string toIcon = Icon.PathOf(root, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(toIcon));
                    File.Copy(fromIcon, toIcon, overwrite: true);
                }
            }
            catch (Exception ex) { return Done("save as " + name + ": " + ex.Message); }
            d.Build.Name = name;
            d.BuildPath = Path.Combine(folder, name + "_build.bytes");
            d.AnimPath = Path.Combine(folder, name + "_anim.bytes");
            d.PagePath = Path.Combine(folder, name + "_0.png");
            d.Keys.Kanim = name;
            Name = name; Folder = folder; ModRoot = FullPath(root); Preview = null; PreviewBank = bank;
            return Save(d, $"as project {name} (from {from})") ?? Packed();
        }

        /// <summary>File > Copy from game...: the loaded kanim of <paramref name="source"/> (a building ID or
        /// a kanim name, KanimImport.Resolve) written into <paramref name="modRoot"/> and opened.
        /// <paramref name="newName"/> null = override: the copy keeps the game kanim's own name, so the mod replaces it (at
        /// boot KAnimGroupFile.AddAnimMod finds the same name and sets its mod data, KAnimGroupFile; live, the
        /// reload makes it the next generation of the boot kanim and every building showing it follows).
        /// Otherwise a new kanim of that name; with <paramref name="cloneBuilding"/> also a new building that is the source
        /// building with this kanim (KanimClones, registered live).</summary>
        public static string CopyFromGame(string modRoot, string source, string newName, bool cloneBuilding = false)
        {
            if (KanimPaint.Unsaved) return Done("save (Ctrl+S) or undo the paint strokes first");
            if (modRoot == null || !Directory.Exists(modRoot)) return Done("no mod folder " + modRoot);
            KAnimFile file = KanimImport.Resolve(source, out string how);
            if (file == null) return Done($"no building or kanim '{source}' is loaded");
            string baseName = KanimImport.BaseName(file);
            string name = newName ?? baseName;
            if (!NameRule.IsMatch(name)) return Done($"'{name}' is not a kanim name (1-48 of a-z, 0-9 and _)" + (newName == null ? ": copy it under a new name" : ""));
            string existing = Locate(name);
            if (newName == null && existing != null)
            {
                // The override copy is already in a mod: open it and save it once, which swaps it in live over the game
                // kanim (KanimReloader.Reload born), instead of refusing.
                Open(name);
                if (Name != name) return Last;
                string lw = Load(out Doc od);
                if (lw != null) return Done(lw);
                PreviewBank = StartBank(od.Anim);
                return Save(od, $"opened the override of {file.name} already in {existing} and swapped it in live");
            }
            if (newName != null && Assets.GetAnim(name + "_kanim") != null) return Done($"'{name}_kanim' already exists: pick another name");
            BuildingDef def = how != null && how.StartsWith("building ", StringComparison.Ordinal) ? Assets.GetBuildingDef(how.Substring(9)) : null;
            if (cloneBuilding && def == null) return Done("a new building needs a building ID as the source, not a kanim name");
            string folder = Path.Combine(Path.Combine(Path.Combine(modRoot, "anim"), "assets"), name);
            if (Directory.Exists(folder)) return Done("already exists: " + folder + " (open it instead)");
            string why = KanimImport.FromGame(file, name, out KanimModel.Build build, out KanimModel.Anim anim, out KanimAtlas.Page page, out string note);
            if (why != null) return Done("copy " + file.name + ": " + why);
            string cloneLine = null;
            if (cloneBuilding)
            {
                why = KanimClones.Write(modRoot, def, name, out cloneLine);
                if (why != null) return Done(why);
            }
            Directory.CreateDirectory(folder);
            // A building source brings its footprint and ports into the PORTS panel (the sidecar default is 1x1 with no
            // ports, KanimPorts.Load); an existing sidecar of that name is kept.
            if (def != null && !File.Exists(KanimPorts.PathOf(modRoot, name)))
            {
                string pe = KanimPorts.Save(modRoot, KanimPorts.FromDef(def, name));
                if (pe != null) note = (note != null ? note + "; " : "") + "ports: " + pe;
            }
            var d = new Doc
            {
                Build = build, Anim = anim, Page = page,
                BuildPath = Path.Combine(folder, name + "_build.bytes"),
                AnimPath = Path.Combine(folder, name + "_anim.bytes"),
                PagePath = Path.Combine(folder, name + "_0.png"),
                Keys = new KanimInterp.Keys { Kanim = name },
                Links = new Dictionary<string, Links.Entry>(StringComparer.Ordinal),
                Note = note,
            };
            Name = name; Folder = folder; ModRoot = modRoot; Preview = null;
            loopInWorld.Clear();
            PreviewBank = StartBank(anim);
            string what = $"copied {how} ({file.name}) " + (newName == null ? "as an override of the game kanim" : "as new kanim " + name) +
                          (cloneLine != null ? "; definition written; Register / Apply makes it usable now" : "");
            return Save(d, what);
        }

        /// <summary>The bank a kanim opens on: a building's "on"/"off" are 3 still frames, so
        /// the working loop is shown, where the moving parts are (algae_distillery: 35 algaeblob elements per frame in
        /// working_loop, the hatch's door frames in working_pre/pst); else the longest bank that is not place/ui.</summary>
        public static string StartBank(KanimModel.Anim anim)
        {
            if (anim == null || anim.Banks.Count == 0) return null;
            KanimModel.Bank loop = anim.Banks.Find(b => b.Name == "working_loop");
            if (loop != null) return loop.Name;
            // The fill meter bank (KanimMeter.BankName) is driven frame by frame by MeterController, never played; its
            // many frames must not outrank idle when the studio reopens.
            KanimModel.Bank best = anim.Banks.Where(b => b.Name != "place" && b.Name != "ui" && b.Name != KanimMeter.BankName)
                .OrderByDescending(b => b.Frames.Count).FirstOrDefault();
            return (best ?? anim.Banks[0]).Name;
        }

        /// <summary>Lets the studio kanim go (the files and the preview stay).</summary>
        public static void Close()
        {
            Name = Folder = ModRoot = PreviewBank = null;
            Preview = null;
            Last = null;
            loopInWorld.Clear();
            Links.DropCache();
        }

        // ------------------------------------------------------------ project files 
                // A project is one kanim in one .kstudio file (a zip, as SAI keeps an image in one .sai file) under
        // <Klei root>/kanim-studio/projects/. While it is open the studio works in its unpacked copy
        // kanim-studio/work/<name>/, which has a mod's shape (anim/assets/<name>/, livedev-keys/, livedev-defs/,
        // livedev-buildings/), so every action and sidecar keeps addressing ModRoot unchanged and the game shows each
        // edit live (KanimReloader born). Save packs the copy into the .kstudio; nothing lands in a mod until
        // File > Export to game/mod.

        /// <summary>The studio's own folder beside mods/ (KMod.Manager.GetDirectory is Util.RootFolder()/mods/).</summary>
        public static string StudioDir() => Path.Combine(Util.RootFolder(), "kanim-studio");

        /// <summary>The unpacked working copy of project <paramref name="name"/>, a mod-shaped root.</summary>
        public static string WorkRoot(string name) => Path.Combine(Path.Combine(StudioDir(), "work"), name);

        /// <summary>The project file of <paramref name="name"/>.</summary>
        public static string ProjectFile(string name) => Path.Combine(Path.Combine(StudioDir(), "projects"), name + ".kstudio");

        /// <summary>True when the open kanim is a project's working copy (not a mod's own folder).</summary>
        public static bool InProject() => Name != null && ModRoot != null && SamePath(ModRoot, WorkRoot(Name));

        /// <summary>Where kanim <paramref name="name"/> is edited: its project working copy when there is one, else
        /// its anim/*/name/ folder in an active mod (KanimEdit.SourceFolder).</summary>
        public static string Locate(string name)
        {
            string anim = Path.Combine(WorkRoot(name ?? ""), "anim");
            if (!string.IsNullOrEmpty(name) && Directory.Exists(anim))
                foreach (string group in Directory.GetDirectories(anim))
                    if (Directory.Exists(Path.Combine(group, name))) return Path.Combine(group, name);
            return Kanim2Save.FolderOf(name) ?? KanimEdit.SourceFolder(name ?? "");
        }

        /// <summary>The saved projects, most recently saved first.</summary>
        public static List<(string name, System.DateTime when)> ProjectFiles()
        {
            var list = new List<(string name, System.DateTime when)>();
            string dir = Path.Combine(StudioDir(), "projects");
            if (Directory.Exists(dir))
                foreach (string f in Directory.GetFiles(dir, "*.kstudio"))
                    list.Add((Path.GetFileNameWithoutExtension(f), File.GetLastWriteTime(f)));
            list.Sort((a, b) => b.when.CompareTo(a.when));
            return list;
        }

        /// <summary>File > New...: a new project <paramref name="name"/> with one bank <paramref name="bank"/>.</summary>
        public static string NewProject(string name, string bank)
        {
            if (KanimPaint.Unsaved) return Done("save (Ctrl+S) or undo the paint strokes first");
            if (!NameRule.IsMatch(name ?? "")) return Done("a kanim name is 1-48 of a-z, 0-9 and _");
            if (File.Exists(ProjectFile(name))) return Done($"a project {name} exists already: open it (File > Open)");
            Aside(name);
            Directory.CreateDirectory(WorkRoot(name));
            string why = Create(WorkRoot(name), name, bank);
            return why ?? Packed();
        }

        /// <summary>File > Save (Ctrl+S): unsaved paint strokes written, then the working copy packed into the project
        /// file (the old one kept as .kstudio.bak). A kanim opened from a mod becomes a project here.</summary>
        public static string SaveProject()
        {
            if (Name == null) return Done("no kanim open");
            if (KanimPaint.Unsaved)
            {
                string s = KanimPaint.Save();
                if (KanimPaint.Unsaved) return Done("the paint strokes were not saved: " + s);
            }
            if (!InProject())
            {
                string from = ModRoot;
                string why = Adopt();
                if (why != null) return Done(why);
                why = Load(out Doc d);
                if (why != null) return Done(why);
                why = Save(d, $"into project {Name} from {from}");
                if (why != null) return why;
            }
            Last = "saved";
            return Packed();
        }

        /// <summary>File > Close project: the studio stays open
        /// with no project. <paramref name="save"/>: File > Save first; a failed save keeps the project open. Without: the
        /// unsaved strokes are dropped and a project's working copy goes back to its project file (the edited copy moves
        /// to kanim-studio/work-prev/, Unpack) with the saved art loaded live (Open), so the edits neither stay in the game
        /// nor come back at the next Open.</summary>
        public static string CloseProject(bool save)
        {
            if (Name == null) return Done("no project open");
            string name = Name, note = "";
            if (NeedsSave())
            {
                if (save)
                {
                    string why = SaveProject();
                    if (why != null) return why;
                }
                else
                {
                    string reload = KanimPaint.Forget();
                    if (reload != null) note += "; reloading the page: " + reload;
                    if (InProject() && File.Exists(ProjectFile(name)))
                    {
                        try
                        {
                            string why = Unpack(name);
                            if (why != null) return Done("close " + name + ": putting the saved copy back failed: " + why);
                        }
                        catch (Exception ex) { return Done("close " + name + ": putting the saved copy back failed: " + ex.Message); }
                        Name = null;
                        string r = Open(name); // the saved art, live
                        if (r != null) note += "; loading the saved art live: " + r;
                        note += "; the unsaved copy is in kanim-studio/work-prev/" + name;
                    }
                }
            }
            Close();
            return Ok("closed project " + name + (save ? "" : " without saving") + note);
        }

        /// <summary>True when the open kanim has changes not in its project file:
        /// unsaved paint strokes, or a project working copy with a file newer than the .kstudio (the same test
        /// <see cref="OpenProject"/> uses). A kanim opened in a mod's own folder has only its strokes to lose.</summary>
        public static bool NeedsSave()
        {
            if (Name == null) return false;
            if (KanimPaint.Unsaved) return true;
            if (!InProject()) return false;
            string file = ProjectFile(Name), work = WorkRoot(Name);
            if (!File.Exists(file)) return true;
            if (!Directory.Exists(work)) return false;
            System.DateTime newest = Directory.GetFiles(work, "*", SearchOption.AllDirectories)
                .Where(f => f.Replace('\\', '/').IndexOf("/livedev-bak/", StringComparison.Ordinal) < 0)
                .Select(File.GetLastWriteTime).DefaultIfEmpty(System.DateTime.MinValue).Max();
            if (newest <= File.GetLastWriteTime(file).AddSeconds(2)) return false;
            // a newer file is not a change
            // by itself (Open re-saves the kanim to load it live, and rewrites the same bytes), so the working copy
            // is compared with the project file's contents.
            try { return !SameAsProject(file, work, Name); }
            catch (Exception ex) { LiveLog.Write("kanim studio: compare " + Name + " with its project file: " + ex.Message); return true; }
        }

        /// <summary>True when every project file of <paramref name="name"/> in <paramref name="work"/> (ProjectEntries) is in
        /// the .kstudio <paramref name="file"/> byte for byte, and the .kstudio holds nothing else.</summary>
        private static bool SameAsProject(string file, string work, string name)
        {
            List<string> rel = ProjectEntries(work, name);
            using (ZipArchive z = ZipFile.OpenRead(file))
            {
                if (z.Entries.Count(en => !en.FullName.EndsWith("/", StringComparison.Ordinal)) != rel.Count) return false;
                foreach (string r in rel)
                {
                    ZipArchiveEntry en = z.GetEntry(r);
                    string f = Path.Combine(work, r);
                    if (en == null || en.Length != new FileInfo(f).Length) return false;
                    byte[] have = File.ReadAllBytes(f);
                    var packed = new byte[have.Length];
                    using (Stream s = en.Open())
                    {
                        int at = 0, n;
                        while (at < packed.Length && (n = s.Read(packed, at, packed.Length - at)) > 0) at += n;
                        if (at != packed.Length) return false;
                    }
                    if (!have.SequenceEqual(packed)) return false;
                }
            }
            return true;
        }

        /// <summary>File > Open...: unpacks project <paramref name="name"/> and opens it. A working copy newer than the
        /// project file (edits never saved into it) is opened as it is; an older one is moved to work-prev/.</summary>
        public static string OpenProject(string name)
        {
            if (KanimPaint.Unsaved && name != Name) return Done("save (Ctrl+S) or undo the paint strokes first");
            string file = ProjectFile(name ?? ""), kept = null;
            if (!File.Exists(file)) return Done("no project file " + file);
            string work = WorkRoot(name);
            System.DateTime newest = Directory.Exists(work)
                ? Directory.GetFiles(work, "*", SearchOption.AllDirectories).Where(f => f.Replace('\\', '/').IndexOf("/livedev-bak/", StringComparison.Ordinal) < 0)
                    .Select(File.GetLastWriteTime).DefaultIfEmpty(System.DateTime.MinValue).Max()
                : System.DateTime.MinValue;
            if (newest > File.GetLastWriteTime(file).AddSeconds(2) && Locate(name)?.StartsWith(work, StringComparison.Ordinal) == true)
                kept = "; its working copy had edits newer than the project file, kept: Save (Ctrl+S) puts them in";
            else
            {
                try
                {
                    string why = Unpack(name);
                    if (why != null) return Done("open " + file + ": " + why);
                }
                catch (Exception ex) { return Done("open " + file + ": " + ex.Message); }
            }
            Name = null;
            string r = Open(name);
            if (r == null && kept != null) Last += kept;
            return r;
        }

        /// <summary>File > Open... (a kanim in a mod): copies it into a new project and opens that.</summary>
        public static string ProjectFromMod(string name)
        {
            if (KanimPaint.Unsaved) return Done("save (Ctrl+S) or undo the paint strokes first");
            string folder = KanimEdit.SourceFolder(name ?? "");
            if (folder == null) return Done("no anim/*/" + name + "/ folder in any active mod");
            if (File.Exists(ProjectFile(name))) return Done($"a project {name} exists already: open it from the project list");
            string modRoot = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(folder)));
            try
            {
                Aside(name);
                if (CopyProject(modRoot, WorkRoot(name), name, backup: false) == 0) return Done("nothing of " + name + " in " + modRoot);
            }
            catch (Exception ex) { return Done("copy " + name + " into a project: " + ex.Message); }
            Name = null;
            string why = Open(name);
            return why ?? Packed();
        }

        /// <summary>File > Copy from game... into a new project (<see cref="CopyFromGame"/> with the project's working
        /// copy as the mod root). Override pressed for a game kanim that already has a project opens that project.</summary>
        public static string CopyFromGameToProject(string source, string newName, bool cloneBuilding)
        {
            if (KanimPaint.Unsaved) return Done("save (Ctrl+S) or undo the paint strokes first");
            KAnimFile file = KanimImport.Resolve(source, out _);
            if (file == null) return Done($"no building or kanim '{source}' is loaded");
            string name = newName ?? KanimImport.BaseName(file);
            if (!NameRule.IsMatch(name ?? "")) return Done($"'{name}' is not a kanim name (1-48 of a-z, 0-9 and _)");
            bool project = File.Exists(ProjectFile(name));
            if (newName != null && project) return Done($"a project {name} exists already: pick another name");
            if (newName == null && project && Locate(name)?.StartsWith(WorkRoot(name), StringComparison.Ordinal) != true)
                return OpenProject(name);
            Directory.CreateDirectory(WorkRoot(name));
            string why = CopyFromGame(WorkRoot(name), source, newName, cloneBuilding);
            // CopyFromGame opens a copy already in a mod in place (existing = Locate), leaving the working copy empty:
            // SaveProject adopts it into the project before packing.
            if (why != null) return why;
            why = InProject() ? Packed() : SaveProject();
            return why ?? (cloneBuilding ? RegisterBuilding() : null);
        }

        /// <summary>File > Export to game/mod...: the project's files (the kanim folder and its sidecars) copied into
        /// <paramref name="modRoot"/>, each overwritten file backed up first (KanimBackup). Same name as a game kanim =
        /// the mod overrides it from the next launch; the studio already shows it live.</summary>
        public static string Export(string modRoot)
        {
            if (Name == null) return Done("no kanim open");
            if (KanimPaint.Unsaved) return Done("save (Ctrl+S) or undo the paint strokes first");
            if (modRoot == null || !Directory.Exists(modRoot)) return Done("no mod folder " + modRoot);
            string k2 = Kanim2Save.SourceOf(Name);
            if (k2 != null)
            {
                string target = Path.Combine(modRoot, "kanim2", Name);
                if (SamePath(target, Path.GetDirectoryName(k2))) return Ok(Name + " already saves into KANIM2 in that mod");
                if (Directory.Exists(Path.Combine(modRoot, "anim", "assets", Name))) return Done("destination still ships classic art; convert it before exporting KANIM2 there");
                try
                {
                    Directory.CreateDirectory(target);
                    foreach (string file in Directory.GetFiles(Path.GetDirectoryName(k2)))
                    {
                        string to = Path.Combine(target, Path.GetFileName(file));
                        KanimBackup.Before(to); File.Copy(file, to, true);
                    }
                    foreach (string sidecar in new[] { KanimInterp.SidecarPath(ModRoot, Name), Icon.PathOf(ModRoot, Name), Links.PathOf(ModRoot, Name) })
                    {
                        if (sidecar == null || !File.Exists(sidecar)) continue;
                        string to = Path.Combine(Path.Combine(modRoot, KanimInterp.SidecarDir), Path.GetFileName(sidecar));
                        Directory.CreateDirectory(Path.GetDirectoryName(to));
                        KanimBackup.Before(to); File.Copy(sidecar, to, true);
                    }
                    return Ok("exported " + Name + " as KANIM2 to " + modRoot);
                }
                catch (Exception ex) { return Done("export KANIM2: " + ex.Message); }
            }
            if (SamePath(modRoot, ModRoot)) return Done(Name + " already lives in that mod");
            int n;
            try { n = CopyProject(ModRoot, modRoot, Name, backup: true, code: false); }
            catch (Exception ex) { return Done("export " + Name + ": " + ex.Message); }
            if (n == 0) return Done("nothing of " + Name + " in " + ModRoot);
            string ownership = Kanim2Save.RecordExport(Name, modRoot);
            if (ownership != null) return Done("exported files, but ownership not recorded: " + ownership);
            exportOwners[Name] = FullPath(modRoot);
            bool clone = File.Exists(Path.Combine(Path.Combine(modRoot, KanimClones.Dir), KanimClones.IdOf(Name) + ".txt"));
            bool code = Directory.Exists(Code.CodeClone.DirOf(ModRoot, KanimClones.IdOf(Name)));
            return Ok($"exported {Name} to {modRoot}: {n} file(s)"
                      + (clone ? "; use Register / Apply to build in the current game" : "")
                      + (code ? "; its code copy stays in the project (exporting code comes later)" : ""));
        }

        private static readonly Dictionary<string, string> exportOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        private static bool converting;

        /// <summary>File > Convert to KANIM2, also callable by a driver. Null on success, otherwise the refusal reason.</summary>
        public static string ConvertToKanim2()
        {
            if (Name == null) return "no kanim open";
            if (converting) return "conversion already running";
            if (Kanim2Save.SourceOf(Name) != null) return "already converted to KANIM2";
            if (KanimPaint.Unsaved) return "save or undo paint before converting";
            string root = exportOwners.TryGetValue(Name, out string exported) ? exported : ModRoot;
            string stage = Path.Combine(root, ".kanim2-stage-" + Guid.NewGuid().ToString("N"));
            bool committed = false, held = false;
            converting = true;
            try
            {
                string why;
                string folder = Path.Combine(root, "anim", "assets", Name);
                why = KanimBytes.ReadBuild(File.ReadAllBytes(Path.Combine(folder, Name + "_build.bytes")), out KanimBytes.Build b);
                if (why != null) return why;
                why = KanimBytes.ReadAnim(File.ReadAllBytes(Path.Combine(folder, Name + "_anim.bytes")), out KanimBytes.Anim a);
                if (why != null) return why;
                KAnimFile active = Assets.GetAnim(Name + "_kanim");
                if (active?.mod == null || !KanimBytes.WriteBuild(b).SequenceEqual(active.mod.build) || !KanimBytes.WriteAnim(a).SequenceEqual(active.mod.anim))
                    return "shipped bytes differ from the live studio generation; export again";
                string[] pngs = Directory.GetFiles(folder, "*.png").OrderBy(x => x, StringComparer.Ordinal).ToArray();
                var pages = new List<Kanim2Convert.Page>();
                foreach (string png in pngs)
                {
                    if (!Kanim2Png.TryReadSize(png, out int w, out int h)) return "cannot read PNG size: " + png;
                    pages.Add(new Kanim2Convert.Page(Path.GetFileName(png), w, h));
                }
                var doc = Kanim2Convert.FromBytes(Name, b, a, pages, out why);
                if (why != null) return why;
                var diags = new List<Kanim2Diagnostic>();
                if (!Kanim2Convert.Compile(doc, i => new[] { pages[i].Width, pages[i].Height }, diags, out var cb, out var ca)) return "KANIM2 compile failed";
                if (!KanimBytes.WriteBuild(cb).SequenceEqual(KanimBytes.WriteBuild(b)) || !KanimBytes.WriteAnim(ca).SequenceEqual(KanimBytes.WriteAnim(a)))
                    return "KANIM2 byte-exact roundtrip failed";
                Directory.CreateDirectory(stage);
                foreach (string png in pngs) File.Copy(png, Path.Combine(stage, Path.GetFileName(png)));
                File.WriteAllText(Path.Combine(stage, Name + ".kanim2.yaml"), Kanim2Schema.Write(doc));
                why = KanimReloader.BeginHandoff(Name, out List<KAnimFile> files);
                if (why != null) return why;
                held = true;
                why = Kanim2Save.Convert(Name, root, stage, files);
                if (why != null) return why;
                committed = true;
                History.ConversionBoundary();
                try { KanimPaint.ConversionBoundary(Name); }
                catch (Exception ex) { LiveLog.Write("KANIM2 paint target rebind: " + ex.Message); }
                PeekCache.Drop();
                Last = "converted " + Name + " to KANIM2";
                return null;
            }
            catch (Exception ex) { return ex.Message; }
            finally
            {
                if (held) KanimReloader.EndHandoff(Name, committed);
                converting = false;
                try { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
                catch (Exception ex) { LiveLog.Write("KANIM2 stage cleanup: " + ex.Message); }
            }
        }

        /// <summary>True when kanim <paramref name="name"/> in mod <paramref name="modTitle"/> was made by the studio: its
        /// livedev-defs/name.kstudio tag, or (made before the tag) any studio sidecar, livedev-defs/name.* or
        /// livedev-keys/name.keys.json.</summary>
        public static bool Tagged(string modTitle, string name)
        {
            KMod.Mod mod = Mods().FirstOrDefault(m => m.title == modTitle);
            if (mod == null || string.IsNullOrEmpty(name)) return false;
            string defs = Path.Combine(mod.ContentPath, "livedev-defs");
            if (Directory.Exists(defs) && (Directory.GetFiles(defs, name + ".*").Length > 0 || Directory.GetDirectories(defs, name + ".*").Length > 0))
                return true;
            string sidecarDir = Path.Combine(mod.ContentPath, KanimInterp.SidecarDir);
            return File.Exists(Path.Combine(sidecarDir, name + ".keys.json"))
                || File.Exists(Path.Combine(sidecarDir, name + ".icon"))
                || File.Exists(Path.Combine(sidecarDir, name + ".links"));
        }

        /// <summary>Local mods the studio made (their kstudio-mod.txt tag), loaded or not yet (a new mod's art loads at
        /// the next launch, so it is not in <see cref="Mods"/> until then).</summary>
        public static List<(string title, string root)> StudioMods()
        {
            var list = new List<(string, string)>();
            string local = Path.Combine(KMod.Manager.GetDirectory(), "Local");
            if (!Directory.Exists(local)) return list;
            foreach (string dir in Directory.GetDirectories(local))
            {
                if (!File.Exists(Path.Combine(dir, "kstudio-mod.txt"))) continue;
                Match t = File.Exists(Path.Combine(dir, "mod.yaml"))
                    ? Regex.Match(File.ReadAllText(Path.Combine(dir, "mod.yaml")), "^title:\\s*\"?([^\"\\r\\n]*)", RegexOptions.Multiline) : Match.Empty;
                list.Add((t.Success && t.Groups[1].Value.Length > 0 ? t.Groups[1].Value : Path.GetFileName(dir), FullPath(dir)));
            }
            return list;
        }

        /// <summary>File > Export > New mod: a local mod mods/Local/<folder>/ made for the open project
        /// (mod.yaml, mod_info.yaml and the studio tag kstudio-mod.txt), the project exported into it, then subscribed
        /// and enabled as KMod.Local does at boot (Local, Manager.EnableMod Manager, which refuses an
        /// empty mod, hence after the export). Its art loads at the next launch; the studio shows it live already.</summary>
        public static string NewModExport(string title)
        {
            if (Name == null) return Done("no kanim open");
            title = (title ?? "").Trim();
            string folder = Regex.Replace(title, "[^A-Za-z0-9_-]+", "_").Trim('_');
            if (folder.Length == 0) return Done("a mod needs a name");
            if (folder.Length > 64) folder = folder.Substring(0, 64);
            string root = Path.Combine(Path.Combine(KMod.Manager.GetDirectory(), "Local"), folder);
            // an unsaved project used to make the folder and then fail the export, leaving an empty
            // studio mod that the next click refused as "exists already". Check first; a studio folder left by such a
            // try (kstudio-mod.txt, no project in it) is reused; a folder this call made is removed if the export fails.
            if (KanimPaint.Unsaved) return Done("save (Ctrl+S) or undo the paint strokes first");
            bool made = false;
            if (Directory.Exists(root) && !(File.Exists(Path.Combine(root, "kstudio-mod.txt")) && !Directory.Exists(Path.Combine(root, "anim"))))
                return Done("a mod folder " + root + " exists already: pick it from the Export list or another name");
            try
            {
                made = !Directory.Exists(root);
                Directory.CreateDirectory(root);
                string q = title.Replace("\"", "'");
                File.WriteAllText(Path.Combine(root, "mod.yaml"),
                    $"title: \"{q}\"\ndescription: \"Kanim {Name}, made with the OniLiveDev kanim studio.\"\nstaticID: \"kstudio.{folder}\"\n");
                File.WriteAllText(Path.Combine(root, "mod_info.yaml"),
                    $"minimumSupportedBuild: {KleiVersion.ChangeList}\nversion: 1.0.0\nAPIVersion: 2\n");
                File.WriteAllText(Path.Combine(root, "kstudio-mod.txt"), "made with the OniLiveDev kanim studio for project " + Name + "\n");
            }
            catch (Exception ex) { return Done("create mod " + root + ": " + ex.Message); }
            string why = Export(root);
            if (why != null)
            {
                if (made) try { Directory.Delete(root, true); } catch (Exception) { }
                return why;
            }
            string line = Last, enabled;
            try
            {
                new KMod.Local("Local", KMod.Label.DistributionPlatform.Local, false);
                KMod.Mod mod = Global.Instance.modManager.mods.Find(m => m.label.distribution_platform == KMod.Label.DistributionPlatform.Local && m.label.id == folder);
                if (mod == null) enabled = "; the game did not list it: enable it in Mods after a relaunch";
                else
                {
                    Global.Instance.modManager.EnableMod(mod.label, true, typeof(KanimStudio));
                    Global.Instance.modManager.Save();
                    enabled = mod.IsEnabledForActiveDlc() ? "; new mod '" + title + "' is enabled" : "; new mod '" + title + "' is listed but NOT enabled: enable it in Mods";
                }
            }
            catch (Exception ex) { enabled = "; registering the mod failed (" + ex.Message + "): enable it in Mods after a relaunch"; }
            return Ok(line + enabled);
        }

        /// <summary>File > Delete studio mod...: a studio-made local mod (kstudio-mod.txt, see
        /// <see cref="StudioMods"/>) unsubscribed and its folder moved out of mods/ into kanim-studio/deleted-mods/
        /// (the backup: move it back to restore). Unsubscribe (Manager) disables it and drops it from the mod list;
        /// for a local mod it never deletes the folder (Mod), hence the move. Art it loaded at boot stays in
        /// memory until the next launch.</summary>
        public static string DeleteStudioMod(string root)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return Done("no mod folder " + root);
            if (!File.Exists(Path.Combine(root, "kstudio-mod.txt"))) return Done(root + " was not made by the studio: delete it by hand");
            if (ModRoot != null && SamePath(root, ModRoot)) return Done("the open project " + Name + " lives in that mod: close it or save it as a project first");
            string folder = Path.GetFileName(FullPath(root));
            string dest = Path.Combine(Path.Combine(StudioDir(), "deleted-mods"), folder + "-" + System.DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            string unsub = "";
            try
            {
                KMod.Mod mod = Global.Instance.modManager.mods.Find(m => m.label.distribution_platform == KMod.Label.DistributionPlatform.Local && m.label.id == folder);
                if (mod != null)
                {
                    Global.Instance.modManager.Unsubscribe(mod.label, typeof(KanimStudio));
                    Global.Instance.modManager.Save();
                    unsub = "; removed from the mod list";
                }
            }
            catch (Exception ex) { unsub = "; removing it from the mod list failed (" + ex.Message + "): disable it in Mods"; }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                try { Directory.Move(root, dest); }
                catch (IOException)
                {
                    CopyTree(root, dest);
                    Directory.Delete(root, true);
                }
            }
            catch (Exception ex) { return Done("move " + root + " to " + dest + ": " + ex.Message + unsub); }
            return Ok("deleted studio mod " + folder + unsub + "; its folder is kept in " + dest + " (move it back to restore); its art leaves the game at the next launch");
        }

        /// <summary>Delete studio mod > the open project: the game's own art
        /// back live (KanimReloader.Revert, every building override restored), the project closed, and its .kstudio and
        /// work folder moved to kanim-studio/deleted-projects/<name>-<stamp>/ (the backup: move them back to restore).</summary>
        public static string DeleteProject()
        {
            if (Name == null) return Done("no project open");
            string name = Name;
            if (!InProject() && !File.Exists(ProjectFile(name))) return Done(name + " is not a studio project (it lives in " + ModRoot + "): nothing to delete here");
            string revert;
            try { RestoreAll(); revert = KanimInstalled.IsInstalled(ModRoot, KanimClones.IdOf(name)) ? "installed snapshot retained" : KanimReloader.Revert(name); }
            catch (Exception ex) { revert = "putting the game's art back failed (" + ex.Message + "): it returns at the next launch"; }
            string dest = Path.Combine(Path.Combine(StudioDir(), "deleted-projects"), name + "-" + System.DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Close();
            try
            {
                Directory.CreateDirectory(dest);
                string file = ProjectFile(name), work = WorkRoot(name);
                if (File.Exists(file)) File.Move(file, Path.Combine(dest, Path.GetFileName(file)));
                if (Directory.Exists(work))
                {
                    string to = Path.Combine(dest, "work");
                    try { Directory.Move(work, to); }
                    catch (IOException) { CopyTree(work, to); Directory.Delete(work, true); }
                }
            }
            catch (Exception ex) { return Done("project " + name + " closed, but moving its files to " + dest + " failed: " + ex.Message); }
            return Ok("deleted project " + name + (revert != null ? "; " + revert : "") + "; its files are kept in " + dest + " (move them back to restore)");
        }

        private static void CopyTree(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            foreach (string d in Directory.GetDirectories(from)) CopyTree(d, Path.Combine(to, Path.GetFileName(d)));
        }

        /// <summary>After a successful action: also pack the project file. Keeps the action's result line.</summary>
        private static string Packed()
        {
            string line = Last, why;
            try { why = Pack(Name); }
            catch (Exception ex) { why = ex.Message; }
            if (TracksNote != null) line += "; " + TracksNote;
            return why == null ? Ok(line + "; project " + ProjectFile(Name)) : Done(line + "; the project file was NOT written: " + why);
        }

        /// <summary>The project's files under <paramref name="root"/>, relative with '/': anim/*/name/**,
        /// livedev-keys/name.keys.json, livedev-defs/name.* (files and the .masks/.lines folders) and the building
        /// clone livedev-buildings/Id.txt. Backups (livedev-bak) and temp files are not part of it.</summary>
        private static List<string> ProjectEntries(string root, string name, bool code = true)
        {
            root = FullPath(root);
            var rel = new List<string>();
            void Add(string f)
            {
                string n = Path.GetFileName(f);
                if (n.StartsWith("._", StringComparison.Ordinal) || n.EndsWith(".tmp", StringComparison.Ordinal)) return;
                rel.Add(FullPath(f).Substring(root.Length + 1).Replace('\\', '/'));
            }
            void AddDir(string dir)
            {
                if (Directory.Exists(dir)) foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) Add(f);
            }
            string anim = Path.Combine(root, "anim");
            if (Directory.Exists(anim)) foreach (string g in Directory.GetDirectories(anim)) AddDir(Path.Combine(g, name));
            string keys = Path.Combine(Path.Combine(root, KanimInterp.SidecarDir), name + ".keys.json");
            if (File.Exists(keys)) Add(keys);
            string icon = Icon.PathOf(root, name);
            if (icon != null && File.Exists(icon)) Add(icon);
            string links = Links.PathOf(root, name);
            if (links != null && File.Exists(links)) Add(links);
            string defs = Path.Combine(root, "livedev-defs");
            if (Directory.Exists(defs))
            {
                foreach (string f in Directory.GetFiles(defs, name + ".*")) Add(f);
                foreach (string d in Directory.GetDirectories(defs, name + ".*")) AddDir(d);
            }
            string clone = Path.Combine(Path.Combine(root, KanimClones.Dir), KanimClones.IdOf(name) + ".txt");
            if (File.Exists(clone)) Add(clone);
            string logic = LogicGraphFiles.PathFor(clone); // the building's flow chart (Building Logic..., LogicGraphRun.cs)
            if (File.Exists(logic)) Add(logic);
            // the building's code copy (Code.CodeClone), packed with the project; Export passes code: false, as the
            // game's code reconstructed on this PC is never shipped as text.
            if (code) AddDir(Code.CodeClone.DirOf(root, KanimClones.IdOf(name)));
            return rel;
        }

        private static int CopyProject(string fromRoot, string toRoot, string name, bool backup, bool code = true)
        {
            int n = 0;
            foreach (string r in ProjectEntries(fromRoot, name, code))
            {
                string to = Path.Combine(toRoot, r);
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                if (backup) KanimBackup.Before(to);
                File.Copy(Path.Combine(fromRoot, r), to, overwrite: true);
                n++;
            }
            return n;
        }

        /// <summary>The open kanim's mod files copied into its project working copy, which becomes the open kanim.</summary>
        private static string Adopt()
        {
            string name = Name;
            try
            {
                Aside(name);
                if (CopyProject(ModRoot, WorkRoot(name), name, backup: false) == 0) return "nothing of " + name + " in " + ModRoot;
            }
            catch (Exception ex) { return "copy " + name + " into a project: " + ex.Message; }
            string folder = Locate(name);
            if (folder == null) return "the project copy of " + name + " has no anim folder";
            ModRoot = FullPath(WorkRoot(name)); Folder = folder;
            return null;
        }

        private static string Pack(string name)
        {
            string root = FullPath(WorkRoot(name)), file = ProjectFile(name), tmp = file + ".tmp";
            // The studio tag: a livedev-defs sidecar, so it travels in the project and through Export
            // (ProjectEntries takes livedev-defs/name.*); File > Open filters mod kanims by it (Tagged).
            if (ProjectEntries(root, name).Count > 0)
            {
                string tag = Path.Combine(Path.Combine(root, "livedev-defs"), name + ".kstudio");
                Directory.CreateDirectory(Path.GetDirectoryName(tag));
                if (!File.Exists(tag)) File.WriteAllText(tag, "made with the OniLiveDev kanim studio\n");
            }
            TracksNote = SyncTracks(root, name);
            List<string> rel = ProjectEntries(root, name);
            if (rel.Count == 0) return "nothing to pack in " + root;
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            if (File.Exists(tmp)) File.Delete(tmp);
            using (ZipArchive z = ZipFile.Open(tmp, ZipArchiveMode.Create))
                foreach (string r in rel)
                    z.CreateEntryFromFile(Path.Combine(root, r), r, System.IO.Compression.CompressionLevel.Optimal);
            if (File.Exists(file)) File.Copy(file, file + ".bak", overwrite: true);
            File.Copy(tmp, file, overwrite: true);
            File.Delete(tmp);
            return null;
        }

        /// <summary>The last pack's tracks line (<see cref="SyncTracks"/>), shown on the save line; null = nothing to say.</summary>
        private static string TracksNote;

        /// <summary>The project's track model: livedev-defs/name.tracks,
        /// a livedev-defs sidecar, so Pack, Unpack and Export carry it like the others (ProjectEntries).</summary>
        public static string TracksPath(string root, string name) => Path.Combine(Path.Combine(root, "livedev-defs"), name + ".tracks");

        /// <summary>The project's *_anim.bytes under <paramref name="root"/> (anim/*/name/), or null.</summary>
        private static string AnimFile(string root, string name)
        {
            string anim = Path.Combine(root, "anim");
            if (!Directory.Exists(anim)) return null;
            foreach (string g in Directory.GetDirectories(anim).OrderBy(x => x, StringComparer.Ordinal))
            {
                string f = Path.Combine(Path.Combine(g, name), name + "_anim.bytes");
                if (File.Exists(f)) return f;
            }
            return null;
        }

        /// <summary>Before every pack: the tracks file made current. Until the dope sheet edits tracks, the studio's
        /// tools still write the anim.bytes, so the tracks are IMPORTED from it whenever it is newer than the tracks file
        /// or there is none (an old project gets its tracks at its next save, the brief's "old projects open through
        /// IMPORT"). Each write keeps a .bak (KanimBackup) and is read back and baked: the line says whether the bake
        /// re-packs the anim byte-equal. Never fails the pack; returns the line for the save message.</summary>
        private static string SyncTracks(string root, string name)
        {
            try
            {
                string ap = AnimFile(root, name), tp = TracksPath(root, name);
                if (ap == null) return null;
                if (File.Exists(tp) && File.GetLastWriteTimeUtc(tp) >= File.GetLastWriteTimeUtc(ap)) return null;
                byte[] src = File.ReadAllBytes(ap);
                string why = KanimModel.ReadAnim(src, out KanimModel.Anim anim);
                if (why != null) return "tracks not written: anim.bytes: " + why;
                // A stored bank that still bakes to the anim's frames is kept (a pulse's groups and parameters outlive
                // an edit to another bank); the rest are imported. An unreadable tracks file imports every bank.
                List<KanimTracks.BankTracks> stored = null;
                if (File.Exists(tp) && ReadTracks(tp, out stored) != null) stored = null;
                List<KanimTracks.BankTracks> banks = CurrentTracks(anim, stored);
                string text = KanimTracks.WriteAll(banks);
                why = KanimTracks.ReadAll(text, out List<KanimTracks.BankTracks> back);
                if (why != null) return "tracks not written: read back: " + why;
                var baked = new KanimModel.Anim
                {
                    Version = anim.Version, HeaderFrames = anim.HeaderFrames, HeaderElements = anim.HeaderElements,
                    Banks = back.Select(KanimTracks.Bake).ToList(), MaxVisSymbolFrames = anim.MaxVisSymbolFrames, Hashes = anim.Hashes,
                };
                bool equal = KanimModel.WriteAnim(baked).SequenceEqual(src);
                Directory.CreateDirectory(Path.GetDirectoryName(tp));
                KanimBackup.Before(tp);
                File.WriteAllText(tp, text);
                string line = $"tracks {banks.Count} banks {banks.Sum(b => b.Parts.Count)} parts {banks.Sum(b => b.KeyCount)} keys, bake "
                    + (equal ? "byte-equal" : "DIFFERS from the anim.bytes");
                LiveLog.Write("kanim studio: " + name + ": " + line);
                return line;
            }
            catch (Exception ex) { return "tracks not written: " + ex.Message; }
        }

        private static string Unpack(string name)
        {
            string file = ProjectFile(name), work = FullPath(WorkRoot(name));
            using (ZipArchive z = ZipFile.OpenRead(file))
            {
                foreach (ZipArchiveEntry en in z.Entries)
                {
                    string to = Path.GetFullPath(Path.Combine(work, en.FullName));
                    if (!to.StartsWith(work + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return "entry outside the project: " + en.FullName;
                }
                Aside(name);
                Directory.CreateDirectory(work);
                foreach (ZipArchiveEntry en in z.Entries)
                {
                    if (en.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                    string to = Path.GetFullPath(Path.Combine(work, en.FullName));
                    Directory.CreateDirectory(Path.GetDirectoryName(to));
                    en.ExtractToFile(to, overwrite: true);
                }
            }
            return null;
        }

        /// <summary>An existing working copy of <paramref name="name"/> moved to kanim-studio/work-prev/ (one kept).</summary>
        private static void Aside(string name)
        {
            string work = WorkRoot(name);
            if (!Directory.Exists(work)) return;
            string prev = Path.Combine(Path.Combine(StudioDir(), "work-prev"), name);
            if (Directory.Exists(prev)) Directory.Delete(prev, true);
            Directory.CreateDirectory(Path.GetDirectoryName(prev));
            Directory.Move(work, prev);
        }

        private static string FullPath(string p) => Path.GetFullPath(p).TrimEnd('/', '\\');

        private static bool SamePath(string a, string b) =>
            a != null && b != null && string.Equals(FullPath(a), FullPath(b), StringComparison.OrdinalIgnoreCase);

        // ------------------------------------------------------------ actions

        /// <summary>A new symbol with one frame: a blank pxW x pxH canvas, or the image at <paramref name="png"/>
        /// (trimmed to its non-transparent pixels when <paramref name="trim"/>), placed on page 0.</summary>
        public static string AddSymbol(string symbol, int pxW, int pxH, string png = null, bool trim = true) =>
            Edit($"symbol {symbol}", d =>
            {
                string why = Pixels(png, trim, ref pxW, ref pxH, out byte[] rgba);
                if (why != null) return why;
                why = KanimCreate.AddSymbol(d.Build, d.Anim, symbol, pxW * KanimAtlas.UnitsPerPixel, pxH * KanimAtlas.UnitsPerPixel, 0);
                if (why != null) return why;
                KanimModel.SymbolFrame f = KanimCreate.Find(d.Build, symbol).Frames[0];
                return Placed(d, f, pxW, pxH, rgba);
            });

        /// <summary>A new layer's blank paper: pxW x pxH, centred on
        /// x = 0 and resting on the floor line y = 0 (anim y runs down, KBatchedAnimController), so it covers the
        /// footprint cells (KanimStudioScreen.Ports.CellRect) instead of straddling the origin.</summary>
        public static string AddLayerSymbol(string symbol, int pxW, int pxH) =>
            Edit($"symbol {symbol}", d =>
            {
                string why = KanimCreate.AddSymbol(d.Build, d.Anim, symbol, pxW * KanimAtlas.UnitsPerPixel, pxH * KanimAtlas.UnitsPerPixel, 0);
                if (why != null) return why;
                KanimModel.SymbolFrame f = KanimCreate.Find(d.Build, symbol).Frames[0];
                f.X = 0f;
                f.Y = -pxH * KanimAtlas.UnitsPerPixel / 2f;
                return Placed(d, f, pxW, pxH, null);
            });

        /// <summary>One PNG, one symbol and one held-frame element in one document undo step.
        /// Offsets locate the image's top-left in building pixels (101 per cell, origin bottom centre, y up).</summary>
        public static string ImportImage(string path, string bank, int frame)
        {
            try
            {
                path = KanimStudioScreen.ToolPaths.Local(path);
                if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase)) return "choose a PNG";
                KanimImageImport.Offset offset = KanimImageImport.Read(path);
                return Edit("import image " + Path.GetFileName(path), d =>
                {
                    int w = 0, h = 0;
                    string why = Pixels(path, false, ref w, ref h, out byte[] rgba);
                    if (why != null) return why;
                    string name = Path.GetFileNameWithoutExtension(path);
                    why = KanimCreate.AddSymbol(d.Build, d.Anim, name, w * KanimAtlas.UnitsPerPixel, h * KanimAtlas.UnitsPerPixel, 0);
                    if (why != null) return why;
                    KanimModel.Symbol symbol = KanimCreate.Find(d.Build, name);
                    KanimModel.SymbolFrame sf = symbol.Frames[0];
                    (int _, int canvasH) = KanimStudioScreen.Ports.Footprint();
                    KanimImageImport.Centre(offset, w, h, out sf.X, out sf.Y, canvasH * 101f);
                    if (offset.Bloom) symbol.Flags |= 1;
                    why = Placed(d, sf, w, h, rgba);
                    // Like a paint program, the new image goes in front: element 0 is drawn in front
                    // (KAnimBatchGroup). Before 0.7.114 the 0 passed here was the symbol frame,
                    // so at stayed -1 and the image was appended behind every existing part.
                    return why ?? KanimCreate.InsertElement(d.Build, d.Anim, bank, frame, name, 0, at: 0);
                });
            }
            catch (Exception ex) { return "import image: " + ex.Message; }
        }

        /// <summary>The footprint changed from <paramref name="oldW"/> x <paramref name="oldH"/> cells to <paramref name="newW"/>
        /// x <paramref name="newH"/>: every footprint paper (a page-0 symbol frame exactly the old footprint,
        /// 100 px a cell, resting on the floor at x = 0, as AddLayerSymbol makes it) is reframed to the new footprint, anchored
        /// on the floor with its pixels kept on their cells (Reframe), so a width 3 -> 4 adds the column on the right like ONI. Other papers are left alone.</summary>
        public static string FitFootprint(int oldW, int oldH, int newW, int newH) =>
            Edit($"footprint papers {oldW}x{oldH} -> {newW}x{newH}", d =>
            {
                float u = KanimAtlas.UnitsPerPixel;
                int n = 0;
                foreach (KanimModel.Symbol sym in d.Build.Symbols)
                    foreach (KanimModel.SymbolFrame sf in sym.Frames)
                    {
                        if (sf.ImageIdx != 0) continue;
                        if (Math.Abs(sf.W - oldW * 100 * u) > 0.5f || Math.Abs(sf.H - oldH * 100 * u) > 0.5f) continue;
                        if (Math.Abs(sf.X) > 0.5f || Math.Abs(sf.Y + oldH * 50 * u) > 0.5f) continue;
                        KanimAtlas.Rect r = KanimAtlas.PixelRect(sf, d.Page.W, d.Page.H);
                        int pw = newW * 100, ph = newH * 100;
                        // The cells sit half a cell off the centre for an even width (CellRect, KanimStudioScreen.cs), so
                        // the old pixels move by that difference to stay on their cells, as the ports do.
                        int keep = -50 * (((newW + 1) % 2) - ((oldW + 1) % 2));
                        string why = Reframe(d, sf, r, pw, ph, (pw - r.W) / 2 + keep, ph - r.H);
                        if (why != null) return why;
                        // Reframe holds the pixels still on screen; the paper goes back on the footprint (x = 0, on the
                        // floor), which carries the pixels by the cell shift.
                        sf.X = 0f;
                        sf.Y = -ph * u / 2f;
                        n++;
                    }
                if (n == 0) return "no footprint papers to fit";
                d.Note = $"{n} paper(s) fitted to {newW}x{newH}";
                return null;
            });

        /// <summary>One more frame of <paramref name="symbol"/>, blank or from an image, placed on page 0.</summary>
        public static string AddSymbolFrame(string symbol, int pxW, int pxH, string png = null, bool trim = true) =>
            Edit($"symbol {symbol} frame", d =>
            {
                string why = Pixels(png, trim, ref pxW, ref pxH, out byte[] rgba);
                if (why != null) return why;
                why = KanimCreate.AddSymbolFrame(d.Build, symbol, out int n, pxW * KanimAtlas.UnitsPerPixel, pxH * KanimAtlas.UnitsPerPixel);
                if (why != null) return why;
                return Placed(d, KanimCreate.SymbolFrameOf(d.Build, KanimModel.Hash(symbol), n), pxW, pxH, rgba);
            });

        public static string RemoveSymbol(string symbol) =>
            Edit($"remove symbol {symbol}", d => KanimCreate.RemoveSymbol(d.Build, d.Anim, symbol), preserveLinks: true);

        public static string NewBank(string bank, int frames) =>
            Edit($"bank {bank}", d => { string why = KanimCreate.NewBank(d.Anim, bank, frames); if (why == null) PreviewBank = bank; return why; });

        public static string RemoveBank(string bank) =>
            Edit($"remove bank {bank}", d =>
            {
                string why = KanimCreate.RemoveBank(d.Anim, bank);
                if (why == null)
                {
                    d.Keys.Banks.RemoveAll(k => k.bank == bank);
                    loopInWorld.Remove(bank);
                    if (PreviewBank == bank) PreviewBank = d.Anim.Banks[0].Name;
                }
                return why;
            });

        /// <summary>A frame at <paramref name="at"/>: a copy of <paramref name="copyOf"/>, or empty for -1. Keys at or
        /// after it move up by one.</summary>
        public static string InsertFrame(string bank, int at, int copyOf) =>
            Edit($"{bank} frame {at}", d =>
            {
                string why = KanimCreate.InsertFrame(d.Anim, bank, at, copyOf);
                if (why == null) ShiftKeys(d, bank, at, +1);
                return why;
            });

        public static string RemoveFrame(string bank, int at) =>
            Edit($"remove {bank} frame {at}", d =>
            {
                string why = KanimCreate.RemoveFrame(d.Anim, bank, at);
                if (why == null) ShiftKeys(d, bank, at, -1);
                return why;
            });

        public static string AddElement(string bank, int frame, string symbol, int symbolFrame) =>
            Edit($"{bank} frame {frame} + {symbol}", d => KanimCreate.InsertElement(d.Build, d.Anim, bank, frame, symbol, symbolFrame));

        public static string RemoveElement(string bank, int frame, int at) =>
            Edit($"{bank} frame {frame} - element {at}", d => KanimCreate.RemoveElement(d.Anim, bank, frame, at));

        /// <summary>Moves element <paramref name="from"/> of frame <paramref name="frame"/> of <paramref name="bank"/> to
        /// position <paramref name="to"/>. The game draws a frame's elements in file order (KanimEdit.MoveElement's note),
        /// so this is the layer order.</summary>
        public static string MoveElement(string bank, int frame, int from, int to) =>
            Edit($"{bank} frame {frame} element {from} -> {to}", d =>
            {
                KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
                if (b == null) return "no bank " + bank;
                if (frame < 0 || frame >= b.Frames.Count) return $"no frame {frame}";
                List<KanimModel.Element> e = b.Frames[frame].Elements;
                if (from < 0 || from >= e.Count || to < 0 || to >= e.Count) return $"no element {from} or {to} (frame has {e.Count})";
                KanimModel.Element moved = e[from];
                e.RemoveAt(from);
                e.Insert(to, moved);
                return null;
            });

        /// <summary>Element <paramref name="at"/> of frame <paramref name="frame"/> of <paramref name="bank"/>: moved by
        /// (<paramref name="dx"/>, <paramref name="dy"/>), turned by <paramref name="degrees"/> about its own origin and
        /// scaled by <paramref name="scale"/> (the 2x3 matrix of KanimModel.Element: linear part R(d) * L * s, translation
        /// + d).</summary>
        public static string TransformElement(string bank, int frame, int at, float dx, float dy, float degrees, float scale) =>
            Keyed.Elements(bank, frame, new[] { at }, $"{bank} frame {frame} element {at} transform", e =>
            {
                float r = degrees * Mathf.Deg2Rad, c = Mathf.Cos(r), s = Mathf.Sin(r);
                float a00 = (c * e.M00 - s * e.M10) * scale, a10 = (s * e.M00 + c * e.M10) * scale;
                float a01 = (c * e.M01 - s * e.M11) * scale, a11 = (s * e.M01 + c * e.M11) * scale;
                e.M00 = a00; e.M10 = a10; e.M01 = a01; e.M11 = a11;
                e.M02 += dx; e.M12 += dy;
            });

        /// <summary>Every element <paramref name="ats"/> of frame <paramref name="frame"/> of <paramref name="bank"/> run
        /// through <paramref name="op"/> in one edit (one write and one reload): the layer list's multi-selection
        /// moves or sets the opacity of all its layers at once.</summary>
        public static string EachElement(string bank, int frame, IList<int> ats, string what, Action<KanimModel.Element> op) =>
            Keyed.Elements(bank, frame, ats, $"{bank} frame {frame} elements {string.Join(",", ats)} {what}", op);

        /// <summary>Removes the elements <paramref name="ats"/> of a frame in one edit, the highest index first so the
        /// lower ones keep their place.</summary>
        public static string RemoveElements(string bank, int frame, IList<int> ats) =>
            Edit($"{bank} frame {frame} - elements {string.Join(",", ats)}", d =>
            {
                foreach (int at in ats.Distinct().OrderByDescending(x => x))
                {
                    string r = KanimCreate.RemoveElement(d.Anim, bank, frame, at);
                    if (r != null) return r;
                }
                return null;
            });

        /// <summary>Canvas > Flip / Rotate: every element of every frame of every bank, mirrored or turned
        /// as one picture. <paramref name="kind"/> 0 flips horizontally, 1 vertically, 2 turns 90 degrees counter-clockwise,
        /// 3 clockwise. The pivot is (0, cy): x = 0 is the building's origin column (it stays on its cells), cy the middle
        /// of the union of every element's symbol-frame bounds. Anim y runs down (the -animScale y scale,
        /// KBatchedAnimController), so a visual clockwise turn is (x, y) -> (-y, x). The page is not touched: the
        /// element matrices carry the mirror or turn.</summary>
        public static string CanvasOp(int kind) =>
            Edit("canvas " + (kind == 0 ? "flip horizontal" : kind == 1 ? "flip vertical" : kind == 2 ? "rotate 90 ccw" : "rotate 90 cw"), d =>
            {
                if (kind < 0 || kind > 3) return "no canvas op " + kind;
                float y0 = float.MaxValue, y1 = float.MinValue;
                int n = 0;
                foreach (KanimModel.Bank b in d.Anim.Banks)
                    foreach (KanimModel.Frame f in b.Frames)
                        foreach (KanimModel.Element e in f.Elements)
                        {
                            KanimModel.SymbolFrame sf = KanimCreate.SymbolFrameOf(d.Build, e.Symbol, e.Frame);
                            if (sf == null) continue;
                            foreach (var (cx, cy) in new[] { (-1f, -1f), (1f, -1f), (-1f, 1f), (1f, 1f) })
                            {
                                float lx = sf.X + cx * sf.W / 2f, ly = sf.Y + cy * sf.H / 2f;
                                float y = e.M10 * lx + e.M11 * ly + e.M12;
                                y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
                            }
                            n++;
                        }
                if (n == 0) return "no elements to transform";
                float py = (y0 + y1) / 2f;
                foreach (KanimModel.Bank b in d.Anim.Banks)
                    foreach (KanimModel.Frame f in b.Frames)
                        foreach (KanimModel.Element e in f.Elements)
                        {
                            float m00 = e.M00, m01 = e.M01, m10 = e.M10, m11 = e.M11, tx = e.M02, ty = e.M12 - py;
                            switch (kind)
                            {
                                case 0: e.M00 = -m00; e.M01 = -m01; e.M02 = -tx; break;
                                case 1: e.M10 = -m10; e.M11 = -m11; e.M12 = py - ty; break;
                                case 2: e.M00 = m10; e.M01 = m11; e.M10 = -m00; e.M11 = -m01; e.M02 = ty; e.M12 = py - tx; break;
                                case 3: e.M00 = -m10; e.M01 = -m11; e.M10 = m00; e.M11 = m01; e.M02 = -ty; e.M12 = py + tx; break;
                            }
                        }
                d.Note = $"{n} element(s) about (0, {py:0.#})";
                return null;
            }, preserveLinks: true);

        /// <summary>Canvas > Change Canvas Size: the paper of element <paramref name="at"/> (its symbol
        /// frame, the paint area the studio outlines) becomes <paramref name="pxW"/> x <paramref name="pxH"/> pixels.
        /// <paramref name="anchor"/> 0..8 picks the 3x3 cell (row-major, 0 = top left) the old pixels keep to; they stay
        /// where they are on screen and anything outside the new rect is cropped. The bounds X, Y move so the kept pixels
        /// do not shift (bbox min = top left: anim y runs down, KBatchedAnimController). The old rect is cleared
        /// before the frame is placed again on page 0.</summary>
        public static string CanvasSize(string bank, int frame, int at, int pxW, int pxH, int anchor) =>
            Edit($"canvas size {pxW}x{pxH} anchor {anchor}", d =>
            {
                if (anchor < 0 || anchor > 8) return "no anchor " + anchor;
                string why = PaperOf(d, bank, frame, at, out KanimModel.SymbolFrame sf, out KanimAtlas.Rect r);
                if (why != null) return why;
                if (r.W == pxW && r.H == pxH) return $"already {pxW}x{pxH}";
                int ax = anchor % 3, ay = anchor / 3;
                return Reframe(d, sf, r, pxW, pxH, ax * (pxW - r.W) / 2, ay * (pxH - r.H) / 2);
            });

        /// <summary>Canvas > Crop Canvas by Selection: the paper of element <paramref name="at"/> cut down to
        /// the <paramref name="w"/> x <paramref name="h"/> pixels whose top-left is (<paramref name="x"/>, <paramref name="y"/>)
        /// in the old paper (rows top down); the kept pixels stay where they are on screen (Reframe).</summary>
        public static string CanvasCrop(string bank, int frame, int at, int x, int y, int w, int h) =>
            Edit($"canvas crop {w}x{h} at {x},{y}", d =>
            {
                string why = PaperOf(d, bank, frame, at, out KanimModel.SymbolFrame sf, out KanimAtlas.Rect r);
                if (why != null) return why;
                if (w < 1 || h < 1 || x < 0 || y < 0 || x + w > r.W || y + h > r.H) return $"{w}x{h} at {x},{y} is not inside the {r.W}x{r.H} paper";
                if (w == r.W && h == r.H) return "the selection is the whole paper";
                return Reframe(d, sf, r, w, h, -x, -y);
            });

        /// <summary>Canvas > Change Canvas Resolution: the pixels of element <paramref name="at"/>'s paper
        /// resampled to <paramref name="pxW"/> x <paramref name="pxH"/> (nearest texel, or bilinear on premultiplied alpha
        /// when <paramref name="smooth"/>). Units per pixel stay, so the picture grows or shrinks on screen like SAI's at a
        /// fixed zoom; its centre (the bounds X, Y) stays put.</summary>
        public static string CanvasResolution(string bank, int frame, int at, int pxW, int pxH, bool smooth) =>
            Edit($"canvas resolution {pxW}x{pxH}" + (smooth ? " smooth" : ""), d =>
            {
                string why = PaperOf(d, bank, frame, at, out KanimModel.SymbolFrame sf, out KanimAtlas.Rect r);
                if (why != null) return why;
                if (pxW < 1 || pxH < 1 || pxW > KanimAtlas.MaxSide || pxH > KanimAtlas.MaxSide) return $"{pxW}x{pxH} is outside 1..{KanimAtlas.MaxSide}";
                if (r.W < 1 || r.H < 1) return "the paper has no pixels";
                if (r.W == pxW && r.H == pxH) return $"already {pxW}x{pxH}";
                byte[] src = d.Page.Rgba;
                int pw = d.Page.W;
                var rgba = new byte[pxW * pxH * 4];
                for (int y = 0; y < pxH; y++)
                    for (int x = 0; x < pxW; x++)
                    {
                        int o = (y * pxW + x) * 4;
                        if (!smooth)
                        {
                            int sx = Math.Min(r.W - 1, x * r.W / pxW), sy = Math.Min(r.H - 1, y * r.H / pxH);
                            Buffer.BlockCopy(src, ((r.Y + sy) * pw + r.X + sx) * 4, rgba, o, 4);
                            continue;
                        }
                        float fx = Math.Max(0f, Math.Min(r.W - 1f, (x + 0.5f) * r.W / pxW - 0.5f));
                        float fy = Math.Max(0f, Math.Min(r.H - 1f, (y + 0.5f) * r.H / pxH - 0.5f));
                        int x0 = (int)fx, y0 = (int)fy, x1 = Math.Min(r.W - 1, x0 + 1), y1 = Math.Min(r.H - 1, y0 + 1);
                        float tx = fx - x0, ty = fy - y0;
                        float a = 0f, cr = 0f, cg = 0f, cb = 0f;
                        foreach (var (qx, qy, wt) in new[] { (x0, y0, (1 - tx) * (1 - ty)), (x1, y0, tx * (1 - ty)), (x0, y1, (1 - tx) * ty), (x1, y1, tx * ty) })
                        {
                            int q = ((r.Y + qy) * pw + r.X + qx) * 4;
                            float qa = src[q + 3] / 255f * wt;
                            a += qa; cr += src[q] * qa; cg += src[q + 1] * qa; cb += src[q + 2] * qa;
                        }
                        if (a <= 0f) continue;
                        rgba[o] = (byte)Math.Min(255, (int)Math.Round(cr / a));
                        rgba[o + 1] = (byte)Math.Min(255, (int)Math.Round(cg / a));
                        rgba[o + 2] = (byte)Math.Min(255, (int)Math.Round(cb / a));
                        rgba[o + 3] = (byte)Math.Min(255, (int)Math.Round(a * 255f));
                    }
                for (int y = 0; y < r.H; y++) Array.Clear(d.Page.Rgba, ((r.Y + y) * d.Page.W + r.X) * 4, r.W * 4);
                float ux = sf.W / r.W, uy = sf.H / r.H;
                why = Placed(d, sf, pxW, pxH, rgba);
                if (why != null) return why;
                sf.W = pxW * ux; sf.H = pxH * uy;
                d.Note = $"{r.W}x{r.H} -> {pxW}x{pxH}, " + d.Note;
                return null;
            });

        /// <summary>Layer > Rename Layer: symbol <paramref name="from"/> becomes <paramref name="to"/> in the
        /// build (symbol hash and name table) and in every element that draws it (symbol and folder hash, KanimCreate
        /// writes Folder = the symbol hash), so its other frames and banks follow.</summary>
        public static string RenameSymbol(string from, string to) =>
            Edit($"rename symbol {from} -> {to}", d =>
            {
                if (string.IsNullOrEmpty(to) || !System.Text.RegularExpressions.Regex.IsMatch(to, "^[a-z0-9_]{1,48}$")) return "a layer name is 1-48 of a-z, 0-9, _";
                int oh = KanimModel.Hash(from), nh = KanimModel.Hash(to);
                if (oh == nh) return "same name";
                KanimModel.Symbol sym = d.Build.Symbols.FirstOrDefault(x => x.Hash == oh);
                if (sym == null) return "no symbol " + from;
                if (d.Build.Symbols.Any(x => x.Hash == nh)) return "a symbol " + to + " already exists";
                sym.Hash = nh;
                int n = 0;
                foreach (KanimModel.Frame f in d.Anim.Banks.SelectMany(b => b.Frames))
                    foreach (KanimModel.Element e in f.Elements)
                    {
                        if (e.Symbol == oh) { e.Symbol = nh; n++; }
                        if (e.Folder == oh) e.Folder = nh;
                    }
                d.Build.Hashes.RemoveAll(h => h.Hash == oh);
                KanimCreate.Name(d.Build.Hashes, to);
                if (!d.Anim.Banks.Any(b => b.RootSymbol == oh)) d.Anim.Hashes.RemoveAll(h => h.Hash == oh);
                KanimCreate.Name(d.Anim.Hashes, to);
                d.Note = n + " element(s)";
                return null;
            }, preserveLinks: true);

        /// <summary>The paper (symbol frame on page 0 and its pixel rect) of element <paramref name="at"/> of frame
        /// <paramref name="frame"/> of <paramref name="bank"/>. Null on success, else why.</summary>
        private static string PaperOf(Doc d, string bank, int frame, int at, out KanimModel.SymbolFrame sf, out KanimAtlas.Rect r)
        {
            sf = null; r = default;
            KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
            if (b == null) return "no bank " + bank;
            if (frame < 0 || frame >= b.Frames.Count) return $"no frame {frame}";
            List<KanimModel.Element> els = b.Frames[frame].Elements;
            if (at < 0 || at >= els.Count) return $"no element {at}";
            sf = KanimCreate.SymbolFrameOf(d.Build, els[at].Symbol, els[at].Frame);
            if (sf == null) return "the element's symbol frame is not in the build";
            if (sf.ImageIdx != 0) return $"the symbol frame is on page {sf.ImageIdx}; the studio edits page 0";
            r = KanimAtlas.PixelRect(sf, d.Page.W, d.Page.H);
            return null;
        }

        /// <summary>The paper <paramref name="r"/> of <paramref name="sf"/> becomes <paramref name="pxW"/> x
        /// <paramref name="pxH"/>, the old top-left landing at (<paramref name="ox"/>, <paramref name="oy"/>) of the new rect
        /// (rows top down); pixels outside are cropped. The bounds X, Y move so the kept pixels do not shift (bbox min = top
        /// left: anim y runs down, KBatchedAnimController). The old rect is cleared before the frame is placed again.</summary>
        private static string Reframe(Doc d, KanimModel.SymbolFrame sf, KanimAtlas.Rect r, int pxW, int pxH, int ox, int oy)
        {
            if (pxW < 1 || pxH < 1 || pxW > KanimAtlas.MaxSide || pxH > KanimAtlas.MaxSide) return $"{pxW}x{pxH} is outside 1..{KanimAtlas.MaxSide}";
            var rgba = new byte[pxW * pxH * 4];
            for (int y = 0; y < r.H; y++)
            {
                int ny = y + oy;
                if (ny < 0 || ny >= pxH) continue;
                for (int x = 0; x < r.W; x++)
                {
                    int nx = x + ox;
                    if (nx < 0 || nx >= pxW) continue;
                    Buffer.BlockCopy(d.Page.Rgba, ((r.Y + y) * d.Page.W + r.X + x) * 4, rgba, (ny * pxW + nx) * 4, 4);
                }
            }
            for (int y = 0; y < r.H; y++) Array.Clear(d.Page.Rgba, ((r.Y + y) * d.Page.W + r.X) * 4, r.W * 4);
            float ux = r.W > 0 ? sf.W / r.W : KanimAtlas.UnitsPerPixel, uy = r.H > 0 ? sf.H / r.H : KanimAtlas.UnitsPerPixel;
            float left = sf.X - sf.W / 2f - ox * ux, top = sf.Y - sf.H / 2f - oy * uy;
            string why = Placed(d, sf, pxW, pxH, rgba);
            if (why != null) return why;
            sf.W = pxW * ux; sf.H = pxH * uy;
            sf.X = left + sf.W / 2f; sf.Y = top + sf.H / 2f;
            d.Note = $"{r.W}x{r.H} -> {pxW}x{pxH}, " + d.Note;
            return null;
        }

        /// <summary>Layer > Duplicate Layer: a new symbol <paramref name="symbol"/> holding the image at
        /// <paramref name="png"/> (the source layer's pixels, untrimmed) with the source symbol frame's bounds, drawn by a
        /// copy of element <paramref name="at"/> (same matrix and colour) inserted at <paramref name="at"/>, so it lists
        /// above the source.</summary>
        public static string DuplicateElement(string bank, int frame, int at, string symbol, string png) =>
            Edit($"{bank} frame {frame} duplicate element {at} as {symbol}", d =>
            {
                KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
                if (b == null) return "no bank " + bank;
                if (frame < 0 || frame >= b.Frames.Count) return $"no frame {frame}";
                List<KanimModel.Element> els = b.Frames[frame].Elements;
                if (at < 0 || at >= els.Count) return $"no element {at}";
                KanimModel.Element e = els[at];
                KanimModel.SymbolFrame sf = KanimCreate.SymbolFrameOf(d.Build, e.Symbol, e.Frame);
                if (sf == null) return "the element's symbol frame is not in the build";
                int pxW = 0, pxH = 0;
                string why = Pixels(png, false, ref pxW, ref pxH, out byte[] rgba);
                if (why != null) return why;
                why = KanimCreate.AddSymbol(d.Build, d.Anim, symbol, sf.W, sf.H, 0);
                if (why != null) return why;
                KanimModel.SymbolFrame nf = KanimCreate.Find(d.Build, symbol).Frames[0];
                why = Placed(d, nf, pxW, pxH, rgba);
                if (why != null) return why;
                nf.X = sf.X; nf.Y = sf.Y; nf.W = sf.W; nf.H = sf.H;
                why = KanimCreate.InsertElement(d.Build, d.Anim, bank, frame, symbol, 0, at);
                if (why != null) return why;
                KanimModel.Element c = els[at];
                c.Flags = e.Flags; c.A = e.A; c.B = e.B; c.G = e.G; c.R = e.R;
                c.M00 = e.M00; c.M10 = e.M10; c.M01 = e.M01; c.M11 = e.M11; c.M02 = e.M02; c.M12 = e.M12; c.Order = e.Order;
                return null;
            });

        /// <summary>Element <paramref name="at"/> of frame <paramref name="frame"/> of <paramref name="bank"/> as
        /// x, y, rotation (degrees), scale x, scale y and alpha. False when there is no such element.</summary>
        public static bool ElementPose(string bank, int frame, int at, out Vector4 pose, out Vector2 scale, out float alpha)
        {
            pose = Vector4.zero; scale = Vector2.one; alpha = 1f;
            if (Name == null || !PeekCache.Get(out PeekCache.Doc pk)) return false;
            KanimModel.Bank b = pk.Anim.Banks.FirstOrDefault(x => x.Name == bank);
            if (b == null || frame < 0 || frame >= b.Frames.Count || at < 0 || at >= b.Frames[frame].Elements.Count) return false;
            KanimModel.Element e = b.Frames[frame].Elements[at];
            float det = e.M00 * e.M11 - e.M01 * e.M10;
            pose = new Vector4(e.M02, e.M12, Mathf.Atan2(e.M10, e.M00) * Mathf.Rad2Deg, 0f);
            scale = new Vector2(Mathf.Sqrt(e.M00 * e.M00 + e.M10 * e.M10), Mathf.Sign(det == 0f ? 1f : det) * Mathf.Sqrt(e.M01 * e.M01 + e.M11 * e.M11));
            alpha = e.A;
            return true;
        }

        /// <summary>The elements of frame <paramref name="frame"/> of <paramref name="bank"/> in file (draw) order, as
        /// symbol name and symbol frame, and the bank's frame count. False when there is no studio kanim or no such bank.</summary>
        public static bool FrameElements(string bank, int frame, out List<(string symbol, int symbolFrame)> elements, out int frames)
        {
            elements = new List<(string, int)>();
            frames = 0;
            if (Name == null || !PeekCache.Get(out PeekCache.Doc pk)) return false;
            KanimModel.Bank b = pk.Anim.Banks.FirstOrDefault(x => x.Name == bank);
            if (b == null) return false;
            frames = b.Frames.Count;
            if (frame < 0 || frame >= frames) return true;
            var names = new Dictionary<int, string>();
            foreach (KanimModel.HashName h in pk.Build.Hashes) names[h.Hash] = h.Name;
            foreach (KanimModel.HashName h in pk.Anim.Hashes) names[h.Hash] = h.Name;
            foreach (KanimModel.Element el in b.Frames[frame].Elements)
                elements.Add((names.TryGetValue(el.Symbol, out string n) ? n : el.Symbol.ToString(), el.Frame));
            return true;
        }

        /// <summary>Marks or unmarks frame <paramref name="frame"/> of <paramref name="bank"/> as a key (sidecar only).</summary>
        public static string ToggleKey(string bank, int frame) =>
            Edit($"{bank} key {frame}", d =>
            {
                KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
                if (b == null) return "no bank " + bank;
                if (frame < 0 || frame >= b.Frames.Count) return $"no frame {frame}";
                List<int> keys = d.Keys.Of(bank) ?? new List<int>();
                d.Keys.Set(bank, keys.Contains(frame) ? keys.Where(k => k != frame) : keys.Concat(new[] { frame }));
                return null;
            });

        /// <summary>Fills every frame between two keys of <paramref name="bank"/> (KanimInterp.Bake).</summary>
        public static string Bake(string bank) =>
            Edit($"bake {bank}", d =>
            {
                List<int> keys = d.Keys.Of(bank);
                if (keys == null || keys.Count < 2) return $"bank {bank} needs two keys to bake between";
                string why = KanimInterp.Bake(d.Build, d.Anim, bank, keys, out int n);
                if (why == null) d.Note = $"baked {n} frame(s) between keys {string.Join(", ", keys)}";
                return why;
            });

        // ------------------------------------------------------------ pulse generator 

        /// <summary>The scratch bank a pulse preview plays in. Apply and Cancel remove it; the pulse dialog removes a
        /// stale one when it opens (Animation > Generate pulse...).</summary>
        public const string PulseScratch = "livedev_pulse_preview";
        private static string pulseBank;
        private static KanimTracks.BankTracks pulseTracks;

        /// <summary>The bank the shown preview was generated from, or null when no preview is up.</summary>
        public static string PulsePreviewOf => pulseBank;

        /// <summary>True when <paramref name="a"/> and <paramref name="b"/> write the same bytes in <paramref name="anim"/>.</summary>
        private static bool SameBank(KanimModel.Anim anim, KanimModel.Bank a, KanimModel.Bank b)
        {
            byte[] W(KanimModel.Bank x) => KanimModel.WriteAnim(new KanimModel.Anim
            {
                Version = anim.Version, Banks = new List<KanimModel.Bank> { x }, MaxVisSymbolFrames = anim.MaxVisSymbolFrames, Hashes = anim.Hashes,
            });
            return W(a).SequenceEqual(W(b));
        }

        /// <summary>The tracks of every bank of <paramref name="anim"/>: a stored bank is kept when it still bakes to the
        /// anim's frames byte-equal (so a pulse's groups and parameters outlive edits to OTHER banks), every other bank is
        /// imported from the anim (the rule: the anim is the truth until the dope sheet edits tracks).</summary>
        private static List<KanimTracks.BankTracks> CurrentTracks(KanimModel.Anim anim, List<KanimTracks.BankTracks> stored)
        {
            var banks = new List<KanimTracks.BankTracks>();
            foreach (KanimModel.Bank b in anim.Banks)
            {
                KanimTracks.BankTracks s = stored?.FirstOrDefault(x => x.Name == b.Name);
                banks.Add(s != null && SameBank(anim, KanimTracks.Bake(s), b) ? s : KanimTracks.Import(b));
            }
            return banks;
        }

        private static string ReadTracks(string path, out List<KanimTracks.BankTracks> banks)
        {
            banks = null;
            return File.Exists(path) ? KanimTracks.ReadAll(File.ReadAllText(path), out banks) : null;
        }

        /// <summary>The tracks to pulse for <paramref name="bank"/>: the stored ones when they still bake to the anim's
        /// frames (they carry an earlier pulse's groups and parameters, so Generate REPLACES that pulse), else imported.
        /// <paramref name="note"/> says which, and warns when a stored pulse no longer matches the frames: the anim was
        /// edited after it, the old pulse is baked into the parts, and only Flatten takes it out.</summary>
        public static string PulseSource(string bank, out KanimTracks.BankTracks t, out string note)
        {
            t = null; note = null;
            if (Name == null) return "no studio kanim: create or open one first";
            if (bank == null || bank == PulseScratch) return "pick the bank to pulse first";
            if (!PeekCache.Get(out PeekCache.Doc d)) return "the kanim files could not be read";
            KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
            if (b == null) return "no bank " + bank;
            if (b.Frames.Count < 2) return $"bank {bank} has {b.Frames.Count} frame(s): a pulse needs at least 2";
            string why = ReadTracks(TracksPath(ModRoot, Name), out List<KanimTracks.BankTracks> stored);
            KanimTracks.BankTracks s = why == null ? stored?.FirstOrDefault(x => x.Name == bank) : null;
            if (s != null && SameBank(d.Anim, KanimTracks.Bake(s), b))
            {
                t = s;
                if (s.Pulse != null) note = "the bank has a pulse: Preview replaces it, hand keys stay";
                return null;
            }
            t = KanimTracks.Import(b);
            if (s?.Pulse != null) note = "the bank was edited after its pulse, so the old pulse is baked in: turn Flatten on to take it out";
            else if (why != null) note = "the tracks file was not read (" + why + "), so the bank is imported from the anim";
            return null;
        }

        /// <summary>Generates <paramref name="p"/> on <paramref name="bank"/>'s tracks (KanimPulse.Generate) and writes the
        /// baked result into the scratch bank, which the canvas then loops; the real bank is untouched until
        /// <see cref="PulseApply"/>.</summary>
        public static string PulsePreview(string bank, KanimPulse.Params p)
        {
            if (bank == PulseScratch) bank = pulseBank;
            string why = PulseSource(bank, out KanimTracks.BankTracks t, out _);
            if (why != null) return Done("pulse preview: " + why);
            why = KanimPulse.Generate(t, p);
            if (why != null) return Done("pulse preview: " + why);
            string res = Edit($"pulse preview of {bank}", d =>
            {
                KanimModel.Bank baked = KanimTracks.Bake(t);
                FitBounds(d.Build, baked, t);
                if (d.Anim.Banks.Any(x => x.Name == PulseScratch))
                {
                    string w = KanimCreate.RemoveBank(d.Anim, PulseScratch);
                    if (w != null) return w;
                }
                string w2 = KanimCreate.NewBank(d.Anim, PulseScratch, baked.Frames.Count);
                if (w2 != null) return w2;
                KanimModel.Bank scratch = d.Anim.Banks.First(x => x.Name == PulseScratch);
                scratch.Frames = baked.Frames;
                scratch.Rate = baked.Rate;
                d.Anim.MaxVisSymbolFrames = Math.Max(d.Anim.MaxVisSymbolFrames, d.Anim.MostElementsInAFrame);
                d.Note = $"{t.KeyCount} keys, {t.Groups.Count(KanimPulse.IsGenerated)} pulse group(s); Apply writes it into {bank}";
                PreviewBank = PulseScratch;
                return null;
            });
            if (res == null) { pulseBank = bank; pulseTracks = t; }
            return res;
        }

        /// <summary>The previewed pulse into its bank: the scratch bank's frames replace the bank's (the triplet keeps a
        /// .bak, Replace), the scratch bank goes, and the tracks file gets the bank's pulse tracks and parameters so a
        /// later Generate regenerates instead of stacking.</summary>
        public static string PulseApply()
        {
            if (pulseBank == null) return Done("pulse: nothing previewed");
            string bank = pulseBank;
            KanimTracks.BankTracks gen = pulseTracks;
            string res = Edit($"pulse {bank}", d =>
            {
                KanimModel.Bank target = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
                KanimModel.Bank scratch = d.Anim.Banks.FirstOrDefault(x => x.Name == PulseScratch);
                if (target == null || scratch == null) return "the preview is gone: preview again";
                if (scratch.Frames.Count != target.Frames.Count) return "the bank changed since the preview: preview again";
                target.Frames = scratch.Frames;
                string w = KanimCreate.RemoveBank(d.Anim, PulseScratch);
                if (w != null) return w;
                PreviewBank = bank;
                return null;
            });
            if (res != null) return res;
            pulseBank = null; pulseTracks = null;
            try
            {
                if (!PeekCache.Get(out PeekCache.Doc d)) return Done($"pulse {bank}: applied, but the tracks file was not written (the kanim files could not be read)");
                string tp = TracksPath(ModRoot, Name);
                ReadTracks(tp, out List<KanimTracks.BankTracks> stored);
                List<KanimTracks.BankTracks> banks = CurrentTracks(d.Anim, stored);
                int at = banks.FindIndex(x => x.Name == bank);
                KanimModel.Bank applied = d.Anim.Banks.First(x => x.Name == bank);
                if (at < 0 || !SameBank(d.Anim, KanimTracks.Bake(gen), applied))
                    return Done($"pulse {bank}: applied, but the tracks file was not written (the bake no longer matches the bank)");
                banks[at] = gen;
                Directory.CreateDirectory(Path.GetDirectoryName(tp));
                KanimBackup.Before(tp);
                File.WriteAllText(tp, KanimTracks.WriteAll(banks));
                return Ok($"pulse applied to {bank}: {gen.KeyCount} keys, {gen.Groups.Count(KanimPulse.IsGenerated)} pulse group(s), tracks file written");
            }
            catch (Exception ex) { return Done($"pulse {bank}: applied, but the tracks file was not written: {ex.Message}"); }
        }

        /// <summary>Takes the scratch bank off (if there is one) and plays the pulsed bank again.</summary>
        public static string PulseCancel()
        {
            string bank = pulseBank;
            pulseBank = null; pulseTracks = null;
            if (Name == null || !PeekCache.Get(out PeekCache.Doc pd) || !pd.Anim.Banks.Any(x => x.Name == PulseScratch))
            {
                if (PreviewBank == PulseScratch) PreviewBank = bank;
                return null;
            }
            return Edit("pulse preview removed", d =>
            {
                string w = KanimCreate.RemoveBank(d.Anim, PulseScratch);
                if (w == null && (PreviewBank == PulseScratch || PreviewBank == null)) PreviewBank = bank ?? d.Anim.Banks[0].Name;
                return w;
            });
        }

        // ------------------------------------------------------------ fill meter generator

        /// <summary>Animation > Generate fill meter...: applies <see cref="KanimMeter.Generate"/> to the current kanim,
        /// unlinks the "meter" bank so it is no longer a linked bank, and saves through the standard Edit/Save path
        /// (KanimBackup + History).</summary>
        public static string GenerateFillMeter(string levelPart, string framePart = null, int frames = 100,
            KanimMeterDirection direction = KanimMeterDirection.Up)
        {
            string level = (levelPart ?? "").Trim();
            string frame = string.IsNullOrWhiteSpace(framePart) ? null : framePart.Trim();
            if (level.Length == 0) return Done("generate fill meter: pick a level part first");
            return Edit($"generate fill meter ({level}, {frames}f {direction})", d =>
            {
                KanimMeterResult r;
                try
                {
                    r = KanimMeter.Generate(d.Build, d.Anim, level, frame, frames, direction);
                }
                catch (Exception ex)
                {
                    return ex.Message;
                }
                if (d.Links != null && d.Links.Remove(KanimMeter.BankName))
                    LiveLog.Write($"LIVEDEV-STUDIO unlinked {KanimMeter.BankName} (fill meter)");
                d.Keys.Banks.RemoveAll(k => k.bank == KanimMeter.BankName);
                PreviewBank = KanimMeter.BankName;
                d.Note = $"{r.MeterFrames} frames, {r.BanksAnchored} bank(s) anchored"
                    + (r.FrameElements > 0 ? ", with frame" : "")
                    + (r.MeterReplaced ? " (replaced meter)" : "");
                return null;
            }, preserveLinks: true);
        }

        // ------------------------------------------------------------ dope sheet 

        /// <summary>The tracks the dope sheet shows for <paramref name="bank"/>: the stored ones when they still bake to the
        /// anim's frames, else imported from the anim (CurrentTracks' rule), then losslessly reduced (KanimTracks.Reduced)
        /// so a key is drawn only where a baked number changes.</summary>
        public static string DopeSource(string bank, out KanimTracks.BankTracks t)
        {
            t = null;
            if (Name == null) return "no studio kanim: create or open one first";
            if (bank == null) return "no bank shown";
            if (bank == PulseScratch) return "a pulse preview is up: Apply or Cancel it first";
            if (!PeekCache.Get(out PeekCache.Doc d)) return "the kanim files could not be read";
            KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
            if (b == null) return "no bank " + bank;
            string why = ReadTracks(TracksPath(ModRoot, Name), out List<KanimTracks.BankTracks> stored);
            KanimTracks.BankTracks s = why == null ? stored?.FirstOrDefault(x => x.Name == bank) : null;
            KanimTracks.BankTracks imp = KanimTracks.Import(b);
            // Stored tracks the dope sheet or PROPERTIES wrote are kept as they are: Reduced drops every key the bake
            // does not need, so a key made with the value already shown (a PROPERTIES diamond) vanished on the next read.
            // Only a file with at least as many keys as the import is reduced.
            t = s != null && SameBank(d.Anim, KanimTracks.Bake(s), b) ? (s.KeyCount >= imp.KeyCount ? KanimTracks.Reduced(s) : s) : KanimTracks.Reduced(imp);
            return null;
        }

        /// <summary>A dope sheet edit: <paramref name="t"/> baked into <paramref name="bank"/> (bounds refitted from the
        /// build, FitBounds; the triplet keeps a .bak, Edit), then the tracks file gets the bank's tracks (a .bak first).
        /// Null on success; the result line is <see cref="Last"/>.</summary>
        public static string DopeApply(string bank, KanimTracks.BankTracks t, string what)
        {
            string res = Edit(what, d =>
            {
                KanimModel.Bank target = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
                if (target == null) return "no bank " + bank;
                if (target.Frames.Count != t.Frames) return "the bank changed meanwhile: try again";
                KanimModel.Bank baked = KanimTracks.Bake(t);
                FitBounds(d.Build, baked, t);
                target.Frames = baked.Frames;
                // Adding track keys or editing a linked bank directly unlinks only that bank
                // (a same-value PROPERTIES diamond leaves baked frames hash-equal, so unlink it explicitly here).
                if (d.Links != null && d.Links.TryGetValue(bank, out Links.Entry link))
                {
                    string why = Links.Hash(target) != link.Hash ? "edited" : "keys";
                    d.Links.Remove(bank);
                    LiveLog.Write($"LIVEDEV-STUDIO unlinked {bank} ({why})");
                }
                d.Anim.MaxVisSymbolFrames = Math.Max(d.Anim.MaxVisSymbolFrames, d.Anim.MostElementsInAFrame);
                d.Note = $"{t.KeyCount} keys";
                return null;
            });
            if (res != null) return res;
            try
            {
                if (!PeekCache.Get(out PeekCache.Doc d)) return Done(what + ": written, but the tracks file was not (the kanim files could not be read)");
                string tp = TracksPath(ModRoot, Name);
                ReadTracks(tp, out List<KanimTracks.BankTracks> stored);
                List<KanimTracks.BankTracks> banks = CurrentTracks(d.Anim, stored);
                int at = banks.FindIndex(x => x.Name == bank);
                KanimModel.Bank written = d.Anim.Banks.First(x => x.Name == bank);
                if (at < 0 || !SameBank(d.Anim, KanimTracks.Bake(t), written))
                    return Done(what + ": written, but the tracks file was not (the bake does not match the bank)");
                banks[at] = t;
                Directory.CreateDirectory(Path.GetDirectoryName(tp));
                KanimBackup.Before(tp);
                File.WriteAllText(tp, KanimTracks.WriteAll(banks));
                return null;
            }
            catch (Exception ex) { return Done(what + ": written, but the tracks file was not: " + ex.Message); }
        }

        /// <summary>Each baked frame's bounds from the build (KanimCreate.FrameBounds), into the frame and the tracks, so
        /// the tracks bake to the saved frames byte-equal.</summary>
        private static void FitBounds(KanimModel.Build build, KanimModel.Bank baked, KanimTracks.BankTracks t)
        {
            for (int f = 0; f < baked.Frames.Count; f++)
            {
                KanimModel.Frame fr = baked.Frames[f];
                if (KanimCreate.FrameBounds(build, fr, out float x, out float y, out float w, out float h)) { fr.X = x; fr.Y = y; fr.W = w; fr.H = h; }
                else { fr.X = fr.Y = fr.W = fr.H = 0; }
                if (f < t.Bounds.Count) t.Bounds[f] = new[] { fr.X, fr.Y, fr.W, fr.H };
                else t.Bounds.Add(new[] { fr.X, fr.Y, fr.W, fr.H });
            }
        }

        // The panel asks every UI frame; these read the files again only when one changed on disk.
        private static (string folder, System.DateTime build, System.DateTime anim, System.DateTime keys) seen;
        private static List<(string bank, int frames)> seenBanks;
        private static List<(string symbol, int frames)> seenSymbols;
        private static KanimInterp.Keys seenKeys;

        private static bool Refresh()
        {
            if (Name == null) return false;
            string[] files = Directory.GetFiles(Folder);
            string bp = files.Where(f => f.EndsWith("_build.bytes", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            string ap = files.Where(f => f.EndsWith("_anim.bytes", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            if (bp == null || ap == null) { seenBanks = null; return false; }
            string sp = KanimInterp.SidecarPath(ModRoot, Name);
            var now = (Folder, File.GetLastWriteTimeUtc(bp), File.GetLastWriteTimeUtc(ap), File.Exists(sp) ? File.GetLastWriteTimeUtc(sp) : System.DateTime.MinValue);
            if (now == seen && seenBanks != null) return true;
            seen = now;
            seenBanks = null;
            if (KanimModel.ReadBuild(File.ReadAllBytes(bp), out KanimModel.Build build) != null || KanimModel.ReadAnim(File.ReadAllBytes(ap), out KanimModel.Anim anim) != null)
                return false;
            var names = new Dictionary<int, string>();
            foreach (KanimModel.HashName h in build.Hashes) names[h.Hash] = h.Name;
            seenSymbols = build.Symbols.Select(x => (names.TryGetValue(x.Hash, out string n) ? n : x.Hash.ToString(), x.Frames.Count)).ToList();
            seenBanks = anim.Banks.Select(b => (b.Name, b.Frames.Count)).ToList();
            seenKeys = File.Exists(sp) && KanimInterp.Read(File.ReadAllText(sp), out KanimInterp.Keys k) == null ? k : null;
            return true;
        }

        /// <summary>The studio kanim's keys of <paramref name="bank"/> (from the sidecar), or empty.</summary>
        public static List<int> KeysOf(string bank) =>
            Refresh() && seenKeys?.Of(bank) is List<int> k ? k : new List<int>();

        /// <summary>The studio kanim's banks and symbols with their frame counts, from disk.</summary>
        public static bool Describe(out List<(string bank, int frames)> banks, out List<(string symbol, int frames)> symbols)
        {
            bool ok = Refresh();
            banks = ok ? seenBanks : new List<(string, int)>();
            symbols = ok ? seenSymbols : new List<(string, int)>();
            return ok && banks.Count > 0;
        }

        /// <summary>Spawns (or re-spawns) the preview effect at the camera, playing <see cref="PreviewBank"/>.</summary>
        public static string ShowPreview()
        {
            if (Name == null) return Done("no studio kanim: create or open one first");
            KAnimFile file = Assets.GetAnim(Name + "_kanim");
            if (file == null) return Done($"'{Name}_kanim' is not loaded");
            // A build with no symbol has nothing to draw; the preview waits for the first one.
            if (file.GetData().build == null || file.GetData().build.symbols.Length == 0) return Done($"{Name} has no symbol yet: add one to see a preview");
            if (Preview != null) UnityEngine.Object.Destroy(Preview.gameObject);
            if (KanimStudioScreen.Instance != null)
            {
                // The studio screen is open: the preview is its centre canvas (UI material), not a world effect.
                Preview = KanimStudioScreen.Instance.Spawn(file, PreviewBank ?? file.GetData().GetAnim(0).name);
                return Ok($"{Name} on the studio canvas, bank {PreviewBank}");
            }
            Vector3 at = Camera.main.transform.position;
            at.z = Grid.GetLayerZ(Grid.SceneLayer.Front);
            Preview = FXHelpers.CreateEffect(Name + "_kanim", at);
            Preview.Play(PreviewBank ?? Preview.AnimFiles[0].GetData().GetAnim(0).name, KAnim.PlayMode.Loop);
            return Ok($"preview of {Name} at the camera, bank {PreviewBank}");
        }

        // ------------------------------------------------------------ building override (dev only, this game launch)

        /// <summary>Building <paramref name="go"/> shows the studio kanim, looping <see cref="PreviewBank"/>, until
        /// <see cref="RestoreBuilding"/> or the end of this game launch (a save does not keep it: a controller's anim files
        /// come from the prefab, not the save). Later studio saves reach it through the reload sweep, which swaps
        /// every controller holding the old generation. Its state machine's own anims are not in the studio kanim,
        /// so <see cref="StudioOverride"/> plays the bank again whenever one of them stops it.</summary>
        public static string OverrideBuilding(GameObject go)
        {
            if (Name == null) return Done("no studio kanim: create or open one first");
            if (go == null || go.GetComponent<Building>() == null) return Done("select a building first");
            KBatchedAnimController c = go.GetComponent<KBatchedAnimController>();
            if (c == null || !c.batchGroupID.IsValid) return Done(go.name + " has no loaded anim controller");
            KAnimFile file = Assets.GetAnim(Name + "_kanim");
            if (file == null) return Done($"'{Name}_kanim' is not loaded");
            KAnimFileData data = file.GetData();
            if (data.build == null || data.build.symbols.Length == 0) return Done($"{Name} has no symbol yet: add one first");
            string bank = PreviewBank ?? data.GetAnim(0).name;
            StudioOverride o = go.GetComponent<StudioOverride>();
            if (o == null)
            {
                o = go.AddComponent<StudioOverride>();
                o.Files = c.AnimFiles;
                o.Anim = c.CurrentAnim?.name;
                o.Mode = c.GetMode();
            }
            o.Kanim = Name;
            o.Bank = bank;
            c.SwapAnims(new[] { file });
            c.Play(bank, KAnim.PlayMode.Loop);
            return Ok($"{go.name} shows {Name}, bank {bank}, until the next launch (was {string.Join(", ", o.Files.Select(f => f.name))}, anim {o.Anim})");
        }

        /// <summary>Building <paramref name="go"/> gets its own anim files back (their current generation) and anim.</summary>
        public static string RestoreBuilding(GameObject go)
        {
            StudioOverride o = go != null ? go.GetComponent<StudioOverride>() : null;
            if (o == null) return Done("that building has no studio override");
            string line = Restore(o);
            return Ok(line);
        }

        /// <summary>Every overridden building gets its own anim back; the count.</summary>
        public static int RestoreAll()
        {
            var all = StudioOverride.Live.ToList();
            foreach (StudioOverride o in all) Restore(o);
            if (all.Count > 0) Ok($"restored {all.Count} building(s)");
            return all.Count;
        }

        public static StudioOverride OverrideOf(GameObject go) => go != null ? go.GetComponent<StudioOverride>() : null;

        public static int Overrides => StudioOverride.Live.Count;

        private static string Restore(StudioOverride o)
        {
            o.enabled = false;
            StudioOverride.Live.Remove(o);
            KBatchedAnimController c = o.GetComponent<KBatchedAnimController>();
            // A file reloaded meanwhile is a newer generation under the same name in Assets.AnimTable.
            KAnimFile[] files = o.Files.Select(f => Assets.GetAnim(f.name) ?? f).ToArray();
            c.SwapAnims(files);
            if (o.Anim != null) c.Play(o.Anim, o.Mode);
            string line = $"{o.gameObject.name} has its own anim back ({string.Join(", ", files.Select(f => f.name))}, anim {o.Anim})";
            UnityEngine.Object.Destroy(o);
            return line;
        }

        /// <summary>Undo and redo of every studio file edit: the dope sheet's key
        /// moves and deletes, layer edits, pulse Apply, ports, anything that writes a project file. KanimBackup.Before
        /// already runs before each such write, so it hands this class the file's bytes first (Record): the writes of one
        /// frame form one step. Only files under the open project's ModRoot count (Export writes another mod), only files
        /// that already exist (a first sidecar stays), and none while KanimPaint.Unsaved (a paint save is the paint
        /// history's own step). Undo puts a step's bytes back and reloads the kanim; the bytes it overwrote become the
        /// redo step. Paint strokes keep their own history: the shared Ctrl+Z takes whichever is newer (PaintAt).</summary>
        internal static class History
        {
            internal sealed class Step
            {
                public string Project;
                public bool Conversion, BeforeConversion;
                /// <summary>kanim2: the kanim whose kanim2 file this step holds (an edit outside any studio project,
                /// Kanim2Save.Save); its undo reloads through the framework (Kanim2Save.Reload) and it is kept whatever
                /// project is open. Null for a project step.</summary>
                public string Kanim2;
                public KBatchedAnimController C;
                public int Frame, PaintAt;
                public readonly List<KeyValuePair<string, byte[]>> Files = new List<KeyValuePair<string, byte[]>>();
                public long Bytes;
            }

            internal sealed class State
            {
                public readonly List<Step> Undo = new List<Step>(), Redo = new List<Step>();
                public bool Applying;
            }

            private static State st;
            internal static State S => st ?? (st = new State());
            internal const int MaxSteps = 50;
            internal const long MaxBytes = 256L << 20;

            internal static void Record(string path)
            {
                try
                {
                    State s = S;
                    if (s.Applying || Name == null || ModRoot == null || KanimPaint.Unsaved) return;
                    // A chart's, .links's or .icon's first write is an undo step too (its undo deletes the file); any other new file is not.
                    if (!File.Exists(path)
                        && !path.EndsWith(LogicGraphFiles.Ext, StringComparison.Ordinal)
                        && !path.EndsWith(".links", StringComparison.Ordinal)
                        && !path.EndsWith(".icon", StringComparison.Ordinal)) return;
                    string full = Path.GetFullPath(path), root = Path.GetFullPath(ModRoot).TrimEnd('/', '\\') + Path.DirectorySeparatorChar;
                    if (!full.StartsWith(root, StringComparison.Ordinal)) return;
                    int frame = Time.frameCount;
                    Step top = s.Undo.Count > 0 ? s.Undo[s.Undo.Count - 1] : null;
                    // A kanim2 file in the open mod's folder: its RecordKanim2 step of this frame already holds it.
                    if (top != null && top.Frame == frame && top.Kanim2 != null && top.Files.Any(f => f.Key == full)) return;
                    if (top == null || top.Conversion || top.Frame != frame || top.Project != Name)
                    {
                        top = new Step { Project = Name, Frame = frame, PaintAt = KanimPaint.UndoCount };
                        s.Undo.Add(top);
                        s.Redo.Clear();
                    }
                    if (top.Files.Any(f => f.Key == full)) return;
                    byte[] b = File.Exists(full) ? File.ReadAllBytes(full) : null; // null: the file did not exist
                    top.Files.Add(new KeyValuePair<string, byte[]>(full, b));
                    top.Bytes += b?.Length ?? 0;
                    Trim(s);
                }
                catch (Exception ex) { LiveLog.Write("LIVEDEV-KANIM-HISTORY record failed for " + path + ": " + ex.Message); }
            }

            /// <summary>kanim2: the bytes of kanim2 file <paramref name="path"/> before an edit of kanim
            /// <paramref name="name"/> writes it (Kanim2Save.Save, before KanimBackup.Before), as an undo step whether
            /// or not a studio project is open: the in-game edits of a kanim2 kanim (inspector, live verbs) get Ctrl+Z
            /// too. Writes of one frame for the same kanim form one step; none while Applying or KanimPaint.Unsaved.</summary>
            internal static void RecordKanim2(string path, string name, KBatchedAnimController c)
            {
                try
                {
                    State s = S;
                    if (s.Applying || KanimPaint.Unsaved || string.IsNullOrEmpty(name)) return;
                    if (!File.Exists(path) && !path.EndsWith(".links", StringComparison.Ordinal) && !path.EndsWith(".icon", StringComparison.Ordinal)) return;
                    string full = Path.GetFullPath(path);
                    int frame = Time.frameCount;
                    Step top = s.Undo.Count > 0 ? s.Undo[s.Undo.Count - 1] : null;
                    if (top == null || top.Frame != frame || top.Kanim2 != name)
                    {
                        top = new Step { Project = Name, Kanim2 = name, C = c, Frame = frame, PaintAt = KanimPaint.UndoCount };
                        s.Undo.Add(top);
                        s.Redo.Clear();
                    }
                    if (top.Files.Any(f => f.Key == full)) return;
                    byte[] b = File.Exists(full) ? File.ReadAllBytes(full) : null;
                    top.Files.Add(new KeyValuePair<string, byte[]>(full, b));
                    top.Bytes += b?.Length ?? 0;
                    Trim(s);
                }
                catch (Exception ex) { LiveLog.Write("LIVEDEV-KANIM-HISTORY kanim2 record failed for " + path + ": " + ex.Message); }
            }

            internal static void ConversionBoundary()
            {
                foreach (Step step in S.Undo.Concat(S.Redo))
                    if (step.Project == Name || step.Kanim2 == Name) step.BeforeConversion = true;
                S.Undo.Add(new Step { Project = Name, Conversion = true, PaintAt = KanimPaint.UndoCount, Frame = -1 });
            }

            /// <summary>kanim2: undo / redo steps kept (both lists), for the inspector's buttons and the self-check.</summary>
            public static int UndoSteps { get { Drop(S.Undo); return S.Undo.Count; } }
            public static int RedoSteps { get { Drop(S.Redo); return S.Redo.Count; } }

            private static void Trim(State s)
            {
                long total = s.Undo.Sum(x => x.Bytes) + s.Redo.Sum(x => x.Bytes);
                while (s.Undo.Count > 1 && (s.Undo.Count > MaxSteps || total > MaxBytes)) { total -= s.Undo[0].Bytes; s.Undo.RemoveAt(0); }
            }

            private static void Drop(List<Step> l) { l.RemoveAll(x => x.Kanim2 == null && x.Project != Name); }

            /// <summary>True when the newest change is a file step (else a paint stroke, or nothing).</summary>
            public static bool UndoIsFile()
            {
                State s = S; Drop(s.Undo);
                return s.Undo.Count > 0 && KanimPaint.UndoCount <= s.Undo[s.Undo.Count - 1].PaintAt;
            }

            public static bool RedoIsFile()
            {
                State s = S; Drop(s.Redo);
                return s.Redo.Count > 0 && KanimPaint.RedoCount <= s.Redo[s.Redo.Count - 1].PaintAt;
            }

            public static bool CanUndo => KanimPaint.UndoCount > 0 || UndoIsFile();
            public static bool CanRedo => KanimPaint.RedoCount > 0 || RedoIsFile();

            /// <summary>Ctrl+Z: the newer of the paint stroke and the file step. Null on success, else why.</summary>
            public static string UndoOne()
            {
                DropNoOps(S.Undo);
                if (!UndoIsFile()) return KanimPaint.Undo() ? null : KanimPaint.TakeRefusal() ?? "nothing to undo";
                return Swap(S.Undo, S.Redo, KanimPaint.RedoCount, "undo");
            }

            public static string RedoOne()
            {
                DropNoOps(S.Redo);
                if (!RedoIsFile()) return KanimPaint.Redo() ? null : KanimPaint.TakeRefusal() ?? "nothing to redo";
                return Swap(S.Redo, S.Undo, KanimPaint.UndoCount, "redo");
            }

            /// <summary>Removes the newest steps whose files already hold what the step would put back (a write at load
            /// that changed no byte), so Ctrl+Z never spends a press, or a kanim reload, on nothing.</summary>
            private static void DropNoOps(List<Step> l)
            {
                Drop(l);
                while (l.Count > 0 && !l[l.Count - 1].Conversion && l[l.Count - 1].Files.All(f => Same(f.Key, f.Value))) l.RemoveAt(l.Count - 1);
            }

            private static bool Same(string path, byte[] b)
            {
                try
                {
                    if (!File.Exists(path)) return b == null;
                    if (b == null) return false;
                    var info = new FileInfo(path);
                    return info.Length == b.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(b);
                }
                catch (Exception) { return false; }
            }

            private static string Swap(List<Step> from, List<Step> to, int paintAt, string what)
            {
                if (KanimPaint.Unsaved) return Done(what + ": save (Ctrl+S) or undo the paint strokes first");
                Step step = from[from.Count - 1];
                if (step.Conversion || step.BeforeConversion) return "cannot undo past Convert to KANIM2; pre-conversion history is retained";
                var back = new Step { Project = step.Project, Kanim2 = step.Kanim2, C = step.C, Frame = -1, PaintAt = paintAt };
                State s = S;
                s.Applying = true;
                try
                {
                    foreach (var f in step.Files)
                    {
                        byte[] now = File.Exists(f.Key) ? File.ReadAllBytes(f.Key) : null;
                        back.Files.Add(new KeyValuePair<string, byte[]>(f.Key, now)); back.Bytes += now?.Length ?? 0;
                        if (f.Value == null) { if (File.Exists(f.Key)) File.Delete(f.Key); continue; } // the step made the file
                        string tmp = f.Key + ".tmp";
                        File.WriteAllBytes(tmp, f.Value);
                        File.Copy(tmp, f.Key, overwrite: true);
                        File.Delete(tmp);
                    }
                }
                catch (Exception ex) { return Done(what + ": write failed: " + ex.Message); }
                finally { s.Applying = false; }
                from.RemoveAt(from.Count - 1);
                to.Add(back);
                Trim(s);
                string line = what + " (" + step.Files.Count + " file(s): " + string.Join(", ", step.Files.Select(f => Path.GetFileName(f.Key))) + ")";
                // A chart-only step needs no kanim reload: the logic screen re-reads the .logic within 0.5 s and the game's
                // copy follows (Logic poll). A reload here staged a new generation per press and freed an older one.
                if (step.Files.All(f => f.Key.EndsWith(LogicGraphFiles.Ext, StringComparison.Ordinal))) return Ok(line);
                // kanim2: the kanim2 file was put back; the framework reloads it (no .bytes triplet to stage).
                if (step.Kanim2 != null)
                {
                    PeekCache.Drop();
                    Links.DropCache();
                    string err = Kanim2Save.Reload(step.C, step.Kanim2, KanimScrub.Frame);
                    if (err == null) LiveLog.Write("LIVEDEV-KANIM-HISTORY kanim2 " + line + " kanim=" + step.Kanim2);
                    return err == null ? Ok(line) : Done(line + ": " + err);
                }
                return Reloaded(what + " (" + step.Files.Count + " file(s): " + string.Join(", ", step.Files.Select(f => Path.GetFileName(f.Key))) + ")");
            }

            /// <summary>Save's reload half: stages the folder's triplet as a new generation and rebinds the preview.</summary>
            private static string Reloaded(string what)
            {
                PeekCache.Drop();
                Links.DropCache();
                if (Kanim2Save.SourceOf(Name) != null)
                {
                    string err = Kanim2Save.Reload(Preview, Name, KanimScrub.Frame);
                    return err == null ? Ok(what + " (KANIM2)") : Done(err);
                }
                string[] files = Directory.GetFiles(Folder).Where(f => !Path.GetFileName(f).StartsWith("._", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal).ToArray();
                string bp = files.FirstOrDefault(f => f.EndsWith("_build.bytes", StringComparison.Ordinal));
                string ap = files.FirstOrDefault(f => f.EndsWith("_anim.bytes", StringComparison.Ordinal));
                string pp = files.FirstOrDefault(f => f.EndsWith(".png", StringComparison.Ordinal));
                if (bp == null || ap == null || pp == null) return Done(what + ": the folder lost its triplet: " + Folder);
                string gen = "studio" + (++generation);
                string staged = KanimReloader.StageDir(Name, gen);
                Directory.CreateDirectory(staged);
                foreach (string f in new[] { bp, ap, pp })
                    File.Copy(f, Path.Combine(staged, Path.GetFileName(f)), overwrite: true);
                string verdict = KanimReloader.Reload(Name, gen, fresh: true, born: true).Text;
                if (verdict.IndexOf("\"ok\":true", StringComparison.Ordinal) < 0)
                    return Done(what + ": files put back, but the reload was refused: " + verdict);
                if (Preview != null && KanimScrub.Holds(Preview))
                    KanimScrub.Rebind(Preview, Math.Min(KanimScrub.Frame, Preview.CurrentAnim != null ? Preview.CurrentAnim.numFrames - 1 : 0));
                else if (Preview != null && PreviewBank != null && Preview.CurrentAnim?.name != PreviewBank)
                    Preview.Play(PreviewBank, KAnim.PlayMode.Loop);
                return Ok(what + " (" + gen + ")");
            }
        }

        /// <summary>every element edit of a frame (the
        /// PROPERTIES steps, the canvas move, the LAYER opacity) goes through the bank's tracks (DopeSource / DopeApply)
        /// instead of the baked frame, so it writes keys. A property with a key at the frame changes that key; with
        /// <see cref="Auto"/> on, a property without one gets a key there (the interpolation of the key before it);
        /// with Auto off, a property with one value for the whole bank (one key or none) changes everywhere, and an
        /// animated property without a key at the frame refuses the edit (key it first). The PROPERTIES diamonds add or
        /// remove a property's key at the frame (<see cref="Toggle"/>; a track's only key stays, as in the dope sheet).</summary>
        internal static class Keyed
        {
            public static bool Auto;

            private static readonly KanimTracks.Prop[] Edited =
                { KanimTracks.Prop.PosX, KanimTracks.Prop.PosY, KanimTracks.Prop.Rot, KanimTracks.Prop.ScaleX, KanimTracks.Prop.ScaleY, KanimTracks.Prop.Skew, KanimTracks.Prop.Opacity };

            private static (string stamp, KanimTracks.BankTracks t) seen;

            /// <summary>The part drawn as element <paramref name="at"/> of <paramref name="frame"/> (KanimTracks.Bake
            /// order: visible parts by ZOrder, ties in part order), or -1.</summary>
            public static int PartAt(KanimTracks.BankTracks t, int frame, int at)
            {
                var on = new List<(double z, int i)>();
                for (int i = 0; i < t.Parts.Count; i++)
                    if (t.Parts[i].Value(KanimTracks.Prop.Visible, frame) >= 0.5) on.Add((t.Parts[i].Value(KanimTracks.Prop.ZOrder, frame), i));
                List<(double z, int i)> o = on.OrderBy(x => x.z).ThenBy(x => x.i).ToList();
                return at >= 0 && at < o.Count ? o[at].i : -1;
            }

            /// <summary>For the PROPERTIES diamonds: 2 = every one of <paramref name="props"/> has a key at the frame,
            /// 1 = one of them changes over the bank (two keys or more), 0 = one value for the whole bank, -1 = unknown.
            /// The tracks are read again only when <paramref name="stamp"/> changes.</summary>
            public static int State(string stamp, string bank, int frame, int at, KanimTracks.Prop[] props)
            {
                string k = Name + "|" + bank + "|" + stamp;
                if (seen.stamp != k || seen.t == null)
                {
                    seen = (k, null);
                    if (DopeSource(bank, out KanimTracks.BankTracks t) != null) return -1;
                    seen = (k, t);
                }
                int pi = PartAt(seen.t, frame, at);
                if (pi < 0) return -1;
                KanimTracks.Part p = seen.t.Parts[pi];
                bool all = true, moving = false;
                foreach (KanimTracks.Prop q in props)
                {
                    KanimTracks.Track tr = p.Tracks.TryGetValue(q, out KanimTracks.Track x) ? x : null;
                    if (tr == null || tr.Find(frame) < 0) all = false;
                    if (tr != null && tr.Keys.Count > 1) moving = true;
                }
                return all ? 2 : moving ? 1 : 0;
            }

            /// <summary>Elements <paramref name="ats"/> of <paramref name="frame"/> baked from the tracks, run through
            /// <paramref name="op"/>, and the changed properties written back as keys (see the class note). Null on
            /// success, else the refusal (also <see cref="Last"/>).</summary>
            public static string Elements(string bank, int frame, IList<int> ats, string what, Action<KanimModel.Element> op)
            {
                string why = DopeSource(bank, out KanimTracks.BankTracks t);
                if (why != null) return Done(what + ": " + why);
                if (frame < 0 || frame >= t.Frames) return Done($"{what}: no frame {frame}");
                var changes = new List<(KanimTracks.Part p, string part, KanimTracks.Prop q, double v)>();
                foreach (int at in ats.Distinct())
                {
                    int pi = PartAt(t, frame, at);
                    if (pi < 0) return Done($"{what}: no element {at}");
                    KanimTracks.Part p = t.Parts[pi];
                    KanimModel.Element e = KanimTracks.BakeElement(t, p, frame);
                    op(e);
                    double[] m = { e.M00, e.M10, e.M01, e.M11, e.M02, e.M12 };
                    if (p.Group >= 0 && p.Group < t.Groups.Count) m = KanimTracks.Mul(Inverse(KanimTracks.GroupAffine(t, p.Group, frame)), m);
                    for (int j = 0; j < 4; j++) m[j] -= p.Value(KanimTracks.Prop.Fix00 + j, frame);
                    var d = Decompose(m[0], m[1], m[2], m[3]);
                    double rot0 = p.Value(KanimTracks.Prop.Rot, frame);
                    double[] now = { m[4], m[5], rot0 + Math.IEEERemainder(d.angle - rot0, 2 * Math.PI), d.sx, d.sy, d.k, e.A };
                    for (int j = 0; j < Edited.Length; j++)
                    {
                        double was = p.Value(Edited[j], frame);
                        if (Math.Abs(now[j] - was) > 1e-4 * Math.Max(1.0, Math.Abs(was))) changes.Add((p, "element " + at, Edited[j], now[j]));
                    }
                    // BakeElement forces the matrix entries flagged in Zeros to (signed) zero: a turn must clear them.
                    double z0 = p.Value(KanimTracks.Prop.Zeros, frame), z1 = KanimTracks.Values(e)[(int)KanimTracks.Prop.Zeros];
                    if (z1 != z0 && changes.Any(c => c.p == p)) changes.Add((p, "element " + at, KanimTracks.Prop.Zeros, z1));
                }
                if (changes.Count == 0) return Done(what + ": no change");
                foreach (var c in changes)
                {
                    string r = Put(c.p, c.q, frame, c.v);
                    if (r != null) return Done($"{what}: {c.part} {r}");
                }
                return DopeApply(bank, t, what + (Auto ? " (auto key)" : ""));
            }

            /// <summary>One property of one part takes <paramref name="v"/> at <paramref name="frame"/>.</summary>
            private static string Put(KanimTracks.Part p, KanimTracks.Prop q, int frame, double v)
            {
                KanimTracks.Track tr = p.Tracks.TryGetValue(q, out KanimTracks.Track x) ? x : null;
                int n = tr?.Keys.Count ?? 0;
                if (n == 0)
                {
                    if (Auto) p.Get(q).Set(frame, v, KanimTracks.IsStep(q) ? KanimTracks.Interp.Hold : KanimTracks.Interp.Linear);
                    else p.Base[(int)q] = v;
                    return null;
                }
                int i = tr.Find(frame);
                if (i >= 0) { KanimTracks.Key k = tr.Keys[i]; k.Value = v; tr.Keys[i] = k; return null; }
                if (Auto) { tr.Set(frame, v, tr.Keys[Math.Max(0, ~i - 1)].Interp); return null; }
                if (n == 1) { KanimTracks.Key k = tr.Keys[0]; k.Value = v; tr.Keys[0] = k; return null; }
                return $"{q} changes over this bank and has no key at frame {frame}: turn on Auto Key (TIMELINE), or click its diamond in PROPERTIES to key it first";
            }

            /// <summary>The PROPERTIES diamond: adds a key at <paramref name="frame"/> (the value shown there) to each of
            /// <paramref name="props"/> that has none, or, when all have one, removes them (never a track's only key).</summary>
            public static string Toggle(string bank, int frame, int at, KanimTracks.Prop[] props)
            {
                string what = $"{bank} frame {frame} element {at} {string.Join("+", props)} key";
                string why = DopeSource(bank, out KanimTracks.BankTracks t);
                if (why != null) return Done(what + ": " + why);
                int pi = PartAt(t, frame, at);
                if (pi < 0) return Done($"{what}: no element {at} at frame {frame}");
                KanimTracks.Part p = t.Parts[pi];
                bool all = props.All(q => p.Tracks.TryGetValue(q, out KanimTracks.Track x) && x.Find(frame) >= 0);
                if (all)
                {
                    foreach (KanimTracks.Prop q in props)
                        if (p.Tracks[q].Keys.Count <= 1)
                            return Done($"{what}: this is the only key of {q}; it holds the value for the whole bank, so it stays");
                    foreach (KanimTracks.Prop q in props) { KanimTracks.Track tr = p.Tracks[q]; tr.Keys.RemoveAt(tr.Find(frame)); }
                    return DopeApply(bank, t, what + " removed");
                }
                foreach (KanimTracks.Prop q in props)
                {
                    KanimTracks.Track tr = p.Get(q);
                    if (tr.Find(frame) >= 0) continue;
                    double v = p.Value(q, frame);
                    int i = tr.Find(frame);
                    KanimTracks.Interp how = KanimTracks.IsStep(q) ? KanimTracks.Interp.Hold
                        : tr.Keys.Count > 0 ? tr.Keys[Math.Max(0, ~i - 1)].Interp : KanimTracks.Interp.Linear;
                    tr.Set(frame, v, how);
                }
                return DopeApply(bank, t, what + " added");
            }

            /// <summary>TIMELINE + Frame: a frame at the end of the bank
            /// that holds the last one (every track holds its last key past it), so the layers carry on. The baked copy
            /// first (InsertFrame), then the tracks one frame longer (DopeApply), so the keys survive.</summary>
            public static string AddFrame(string bank)
            {
                string why = DopeSource(bank, out KanimTracks.BankTracks t);
                if (why != null) return Done("+ frame: " + why);
                int n = t.Frames;
                if (n == 0) return InsertFrame(bank, 0, -1);
                string r = InsertFrame(bank, n, n - 1);
                if (r != null) return r;
                t.Frames = n + 1;
                float[] last = t.Bounds.Count >= n ? t.Bounds[n - 1] : new float[4];
                while (t.Bounds.Count < n) t.Bounds.Add((float[])last.Clone());
                t.Bounds.Add((float[])last.Clone());
                return DopeApply(bank, t, $"{bank} + frame {n} (holds frame {n - 1})");
            }

            /// <summary>Export > Make it a building: the open project becomes a
            /// buildable building, base-game building <paramref name="baseId"/> with this kanim (KanimClones, registered live), and its
            /// PORTS take that building's footprint and ports (KanimPorts.FromDef; the old file keeps a .bak). A pick again
            /// replaces the earlier one. Export carries the definition into the mod.</summary>
            public static string MakeBuilding(string baseId)
            {
                if (Name == null) return Done("no studio kanim: create or open one first");
                BuildingDef def = Assets.GetBuildingDef(baseId);
                if (def == null) return Done("no building " + baseId);
                string path = Path.Combine(Path.Combine(ModRoot, KanimClones.Dir), KanimClones.IdOf(Name) + ".txt");
                try
                {
                    // the kanim gets the
                    // base building's bank names and a "ui" icon symbol first (BuildingParts).
                    string parts = BuildingParts(def);
                    if (parts == null) return Done("make " + Name + " a building: " + Last);
                    string id = KanimClones.IdOf(Name);
                    bool own = File.Exists(path);
                    string line, why = null;
                    if (own)
                    {
                        KanimBackup.Before(path);
                        var lines = File.ReadAllLines(path).ToList();
                        int baseLine = lines.FindIndex(l => l.TrimStart().StartsWith("base=", StringComparison.Ordinal));
                        if (baseLine >= 0) lines[baseLine] = "base=" + def.PrefabID;
                        else lines.Add("base=" + def.PrefabID);
                        File.WriteAllLines(path, lines);
                        line = "updated definition " + id;
                    }
                    else
                    {
                        why = KanimClones.Write(ModRoot, def, Name, out line);
                        line = "wrote definition " + id;
                    }
                    if (why != null) return Done(why);
                    string pp = KanimPorts.PathOf(ModRoot, Name);
                    if (File.Exists(pp)) KanimBackup.Before(pp);
                    string pe = KanimPorts.Save(ModRoot, KanimPorts.FromDef(def, Name));
                    if (pe != null) return Done("ports: " + pe);
                    return RegisterBuilding();
                }
                catch (Exception ex) { return Done("make " + Name + " a building: " + ex.Message); }
            }

            /// <summary>Export > Make it a building > Blank: the open
            /// project becomes a building with no base (KanimClones.Blank): its footprint, ports and build values are the
            /// PORTS pane's (a 1x1 with no ports until drawn), and what it does is its building logic chart. The kanim gets
            /// the banks a building plays ("off", "on", "place", BuildingDef.DefaultAnimState is "off") and a "ui" icon.</summary>
            public static string MakeBlank()
            {
                if (Name == null) return Done("no studio kanim: create or open one first");
                string id = KanimClones.IdOf(Name);
                if (id.Length == 0) return Done("no building ID from " + Name);
                string path = Path.Combine(Path.Combine(ModRoot, KanimClones.Dir), id + ".txt");
                try
                {
                    bool own = File.Exists(path);
                    if (!own && Assets.GetBuildingDef(id) != null) return Done($"a building {id} exists already: pick another name");
                    string parts = BuildingParts(new List<string> { "off", "on", "place", "ui" }, "a blank building");
                    if (parts == null) return Done("make " + Name + " a blank building: " + Last);
                    // An existing file keeps its other lines (the components pane's set. lines); base= becomes none.
                    var lines = own ? File.ReadAllLines(path).Where(l => !l.StartsWith("base=", StringComparison.Ordinal) && !l.StartsWith("# LiveDev building clone", StringComparison.Ordinal)).ToList() : new List<string>();
                    if (own) KanimBackup.Before(path);
                    if (!lines.Any(l => l.StartsWith("kanim=", StringComparison.Ordinal))) lines.Add("kanim=" + Name);
                    if (!lines.Any(l => l.StartsWith("name=", StringComparison.Ordinal))) lines.Add("name=" + Name);
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, "# LiveDev building (KanimClones): a blank building with a studio kanim, registered live\nbase=" + KanimClones.Blank + "\n" + string.Join("\n", lines) + "\n");
                    string pp = KanimPorts.PathOf(ModRoot, Name), pe = null;
                    if (!File.Exists(pp)) pe = KanimPorts.Save(ModRoot, KanimPorts.Load(ModRoot, Name, out _));
                    KanimPorts.Def pd = KanimPorts.Load(ModRoot, Name, out _);
                    if (pe != null) return Done("ports: " + pe);
                    return RegisterBuilding();
                }
                catch (Exception ex) { return Done("make " + Name + " a blank building: " + ex.Message); }
            }

            /// <summary>What a building needs from its kanim: every bank name the base building's kanim has (it plays "off"
            /// by default, BuildingDef.DefaultAnimState, and "place", "ui" and its state anims by name) as a copy of the project's
            /// first drawn bank, linked to that bank in livedev-keys/&lt;name&gt;.links until edited directly (except "ui", which
            /// <see cref="Icon"/> owns), and a "ui" icon setting frame=&lt;src&gt;:0 when none is set, so <see cref="Icon.Refresh"/>
            /// composites the build menu icon on every save and paint. Existing banks and an existing "ui" symbol or icon
            /// setting are left alone. The result line, or null with the reason in Last.</summary>
            public static string BuildingParts(BuildingDef def)
            {
                var names = new List<string>();
                KAnimFile kf = def.AnimFiles != null && def.AnimFiles.Length > 0 ? def.AnimFiles[0] : null;
                KAnimFileData data = kf != null ? kf.GetData() : null;
                if (data != null)
                    for (int i = 0; i < data.animCount; i++)
                    {
                        string n = data.GetAnim(i).name;
                        if (!string.IsNullOrEmpty(n) && !names.Contains(n)) names.Add(n);
                    }
                foreach (string n in new[] { def.DefaultAnimState, "place", "ui" })
                    if (!string.IsNullOrEmpty(n) && !names.Contains(n)) names.Add(n);
                return BuildingParts(names, def.PrefabID);
            }

            /// <summary>BuildingParts for a list of bank names (<paramref name="from"/> names where they came from).</summary>
            public static string BuildingParts(List<string> names, string from)
            {
                var added = new List<string>();
                string icon = "the ui icon was there";
                string r = Edit("building parts of " + from, d =>
                {
                    KanimModel.Bank src = d.Anim.Banks.FirstOrDefault(b => b.Frames.Any(f => f.Elements.Count > 0)) ?? d.Anim.Banks[0];
                    foreach (string n in names)
                    {
                        if (d.Anim.Banks.Any(b => b.Name == n)) continue;
                        var nb = new KanimModel.Bank { Name = n, RootSymbol = KanimModel.Hash(n), Rate = src.Rate };
                        foreach (KanimModel.Frame f in src.Frames) nb.Frames.Add(f.Clone());
                        d.Anim.Banks.Add(nb);
                        KanimCreate.Name(d.Anim.Hashes, n);
                        added.Add(n);
                        // Link every building bank except "ui" (Icon.Compose owns "ui").
                        if (n != "ui" && n != src.Name)
                        {
                            d.Links[n] = new Links.Entry { Source = src.Name, Hash = Links.Hash(nb) };
                            LiveLog.Write($"LIVEDEV-STUDIO linked {n} -> {src.Name}");
                        }
                    }
                    if (!d.Build.Symbols.Any(sy => sy.Hash == KanimModel.Hash("ui")) && Icon.Setting() == null)
                    {
                        // Delegate "ui" to Icon.Refresh (KanimStudio) so it stays live across saves and paints;
                        // if src frame 0 is empty, Icon.Compose returns a non-fatal note and composites on first draw.
                        Icon.Write("frame=" + src.Name + ":0");
                        icon = $"ui icon follows {src.Name} frame 1";
                    }
                    else if (Icon.Setting() != null)
                        icon = "ui icon kept (" + Icon.Describe() + ")";
                    if (added.Count == 0 && icon == "the ui icon was there") { d.Note = "nothing to add"; return null; }
                    d.Note = (added.Count > 0 ? "banks " + string.Join(", ", added) + " (linked to " + src.Name + ")" : "no new banks") + "; " + icon;
                    return null;
                });
                return r != null ? null
                    : (added.Count > 0 ? added.Count + " bank(s) from " + from + " (" + string.Join(", ", added) + ")" : "banks already there") + ", " + icon;
            }

            /// <summary>The building ID the project is defined as (its KanimClones file in the project), or null.</summary>
            public static string BuildingOf()
            {
                if (Name == null || ModRoot == null) return null;
                string path = Path.Combine(Path.Combine(ModRoot, KanimClones.Dir), KanimClones.IdOf(Name) + ".txt");
                if (!File.Exists(path)) return null;
                string b = File.ReadAllLines(path).FirstOrDefault(l => l.StartsWith("base=", StringComparison.Ordinal));
                return KanimClones.IdOf(Name) + (b != null ? " (= " + b.Substring(5) + ")" : "");
            }

            private static double[] Inverse(double[] a)
            {
                double det = a[0] * a[3] - a[2] * a[1];
                if (Math.Abs(det) < 1e-12) return new double[] { 1, 0, 0, 1, 0, 0 };
                double i00 = a[3] / det, i10 = -a[1] / det, i01 = -a[2] / det, i11 = a[0] / det;
                return new[] { i00, i10, i01, i11, -(i00 * a[4] + i01 * a[5]), -(i10 * a[4] + i11 * a[5]) };
            }

            /// <summary>KanimTracks.DecomposeD: (m00, m10, m01, m11) = R(angle) * [[sx, k], [0, sy]].</summary>
            private static (double sx, double sy, double k, double angle) Decompose(double a, double b, double c, double d)
            {
                double sx = Math.Sqrt(a * a + b * b);
                if (sx == 0) return (0, d, c, 0);
                double cs = a / sx, sn = b / sx;
                return (sx, -c * sn + d * cs, c * cs + d * sn, Math.Atan2(sn, cs));
            }
        }

        /// <summary>The folder the last GIF went to; null = &lt;StudioDir&gt;/gif.</summary>
        public static string LastGifDir;

        /// <summary>Where the save prompt starts: the last GIF folder (else &lt;StudioDir&gt;/gif) and &lt;kanim&gt;_&lt;bank&gt;.gif.</summary>
        public static string GifDefaultPath() =>
            Path.Combine(LastGifDir ?? Path.Combine(StudioDir(), "gif"), (Name ?? "kanim") + "_" + (PreviewBank ?? "anim") + ".gif");

        /// <summary>File > Export animation to GIF: the preview bank of the studio kanim, as saved, drawn
        /// frame by frame (KanimGif) into <paramref name="path"/>, which the screen asks for (KanimStudioScreen.AskGif);
        /// null = <see cref="GifDefaultPath"/>. Null on success (Last names the file), else why.</summary>
        public static string ExportGif(string path = null, int scale = 1)
        {
            if (Name == null) return Done("no studio kanim: create or open one first");
            if (KanimPaint.Unsaved) return Done("save (Ctrl+S) or undo the paint strokes first: the GIF is drawn from the saved kanim");
            string why = Load(out Doc d);
            if (why != null) return Done(why);
            string bankName = PreviewBank ?? StartBank(d.Anim);
            KanimModel.Bank bank = d.Anim.Banks.FirstOrDefault(b => b.Name == bankName);
            if (bank == null) return Done("no bank " + bankName + " in " + Name);
            why = KanimGif.Make(d.Build, d.Page, bank, scale, out byte[] gif, out int w, out int h);
            if (why != null) return Done("GIF export: " + why);
            if (string.IsNullOrWhiteSpace(path)) path = Path.Combine(LastGifDir ?? Path.Combine(StudioDir(), "gif"), Name + "_" + bank.Name + ".gif");
            path = path.Trim();
            if (!path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) path += ".gif";
            try
            {
                path = Path.GetFullPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, gif);
                LastGifDir = Path.GetDirectoryName(path);
            }
            catch (Exception ex) { return Done("GIF export: write " + path + " failed: " + ex.Message); }
            return Ok($"exported {bank.Name} as GIF: {bank.Frames.Count} frame(s), {w} x {h} px, {gif.Length:N0} bytes -> {path}");
        }

        // ------------------------------------------------------------ internals

        /// <summary>A refusal: logged, shown, returned.</summary>
        private static string Done(string why)
        {
            Last = why;
            LiveLog.Write("LIVEDEV-KANIM-STUDIO refused: " + why);
            return why;
        }

        /// <summary>A success: logged, shown, null returned.</summary>
        private static string Ok(string line)
        {
            Last = line;
            LiveLog.Write("LIVEDEV-KANIM-STUDIO " + line);
            return null;
        }

        private static string Edit(string what, Func<Doc, string> op, bool preserveLinks = false)
        {
            if (Name == null) return Done("no studio kanim: create or open one first");
            if (KanimPaint.Unsaved) return Done("save or undo the paint strokes first: studio actions reload from disk");
            string why = Load(out Doc d);
            if (why == null) why = op(d);
            if (why != null) return Done(what + ": " + why);
            return Save(d, what, preserveLinks);
        }

        /// <summary>
        /// Inspector edits go KanimEdit.Save straight to the bytes, bypassing <see cref="Save"/> and so
        /// <see cref="Links.Refresh"/>. Called after such a save, this re-saves the open studio kanim so its linked banks
        /// follow the edit at once. A kanim that is not open refreshes when it is opened, since opening saves.
        /// Null on success or when there is nothing to refresh.
        /// </summary>
        public static string AfterInspectorSave(string name)
        {
            if (Name == null || name != Name || Links.Load(ModRoot, Name).Count == 0) return null;
            if (KanimPaint.Unsaved)
            {
                LiveLog.Write("LIVEDEV-KANIM-STUDIO links refresh deferred (unsaved paint)");
                return null;
            }
            return Edit("linked banks after inspector edit", d => null);
        }

        /// <summary>
        /// Banks created by "Make it a building" (<see cref="Keyed.BuildingParts"/>) stay linked
        /// to their source bank (typically "idle") until edited directly; editing (or adding keys to) a linked bank unlinks
        /// only that bank. Stored in <c>&lt;ModRoot&gt;/livedev-keys/&lt;Name&gt;.links</c> as <c>bank=source hash</c>,
        /// staged on <see cref="Doc.Links"/> and persisted by <see cref="Save"/> with <see cref="History"/> and
        /// <see cref="KanimBackup.Before"/> so undo/redo reverts anim and links in lockstep. Global symbol operations pass
        /// <c>preserveLinks: true</c> so renames/deletes/flips re-copy the source instead of spuriously unlinking. Bank
        /// "ui" is never linked here (<see cref="Icon.Compose"/> owns it).
        /// </summary>
        public static class Links
        {
            public struct Entry
            {
                public string Source;
                public string Hash;
            }

            private static (string path, long ticks, long len) cachedStamp;
            private static Dictionary<string, Entry> cachedLinks;

            public static string PathOf(string modRoot, string name) =>
                string.IsNullOrEmpty(modRoot) || string.IsNullOrEmpty(name) ? null : Path.Combine(Path.Combine(modRoot, KanimInterp.SidecarDir), name + ".links");

            public static string SidecarPath() => PathOf(ModRoot, Name);

            internal static void DropCache()
            {
                cachedStamp = default;
                cachedLinks = null;
            }

            /// <summary>Digest of <paramref name="bank"/>'s rate and ordered frame elements (Symbol, Frame, Folder, Flags,
            /// Colour A/B/G/R, Matrix M00..M12, Order), canonicalizing -0f to +0f.</summary>
            public static string Hash(KanimModel.Bank bank)
            {
                if (bank == null) return "";
                using (var ms = new MemoryStream())
                using (var bw = new BinaryWriter(ms))
                {
                    void WF(float v) => bw.Write(v == 0f ? 0f : v);
                    WF(bank.Rate);
                    bw.Write(bank.Frames.Count);
                    foreach (KanimModel.Frame f in bank.Frames)
                    {
                        bw.Write(f.Elements.Count);
                        foreach (KanimModel.Element e in f.Elements)
                        {
                            bw.Write(e.Symbol); bw.Write(e.Frame); bw.Write(e.Folder); bw.Write(e.Flags);
                            WF(e.A); WF(e.B); WF(e.G); WF(e.R);
                            WF(e.M00); WF(e.M10); WF(e.M01); WF(e.M11); WF(e.M02); WF(e.M12);
                            WF(e.Order);
                        }
                    }
                    bw.Flush();
                    using (SHA256 sha = SHA256.Create())
                    {
                        byte[] digest = sha.ComputeHash(ms.ToArray());
                        var sb = new StringBuilder(16);
                        for (int i = 0; i < 8; i++) sb.Append(digest[i].ToString("x2"));
                        return sb.ToString();
                    }
                }
            }

            internal static Dictionary<string, Entry> Parse(string text)
            {
                var map = new Dictionary<string, Entry>(StringComparer.Ordinal);
                if (string.IsNullOrEmpty(text)) return map;
                foreach (string raw in text.Split('\n'))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || eq + 1 >= line.Length) continue;
                    string bank = line.Substring(0, eq).Trim();
                    string[] rhs = line.Substring(eq + 1).Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (rhs.Length < 2) continue;
                    string src = rhs[0], hash = rhs[1];
                    if (bank.Length == 0 || src.Length == 0 || hash.Length == 0 || bank == src || bank == "ui" || src == "ui") continue;
                    map[bank] = new Entry { Source = src, Hash = hash };
                }
                return map;
            }

            internal static string Format(Dictionary<string, Entry> map)
            {
                var sb = new StringBuilder();
                sb.Append("# studio linked banks: <bank>=<source> <hash> (follows source until edited directly)\n");
                if (map != null)
                    foreach (string bank in map.Keys.OrderBy(k => k, StringComparer.Ordinal))
                    {
                        Entry e = map[bank];
                        if (string.IsNullOrEmpty(bank) || string.IsNullOrEmpty(e.Source) || string.IsNullOrEmpty(e.Hash)) continue;
                        sb.Append(bank).Append('=').Append(e.Source).Append(' ').Append(e.Hash).Append('\n');
                    }
                return sb.ToString();
            }

            internal static Dictionary<string, Entry> Load(string modRoot, string name)
            {
                string p = PathOf(modRoot, name);
                if (p == null || !File.Exists(p)) return new Dictionary<string, Entry>(StringComparer.Ordinal);
                try { return Parse(File.ReadAllText(p)); }
                catch (Exception ex) { LiveLog.Write("LIVEDEV-STUDIO links read failed for " + p + ": " + ex.Message); return new Dictionary<string, Entry>(StringComparer.Ordinal); }
            }

            private static Dictionary<string, Entry> Cached()
            {
                string p = SidecarPath();
                if (p == null) return new Dictionary<string, Entry>(StringComparer.Ordinal);
                (string path, long ticks, long len) now;
                if (File.Exists(p))
                {
                    var fi = new FileInfo(p);
                    now = (p, fi.LastWriteTimeUtc.Ticks, fi.Length);
                }
                else now = (p, 0L, -1L);
                if (cachedLinks != null && now == cachedStamp) return cachedLinks;
                cachedStamp = now;
                cachedLinks = now.len >= 0 ? Load(ModRoot, Name) : new Dictionary<string, Entry>(StringComparer.Ordinal);
                return cachedLinks;
            }

            /// <summary>The source bank that <paramref name="bank"/> follows, or null if not linked.</summary>
            public static string SourceOf(string bank) =>
                bank != null && Cached().TryGetValue(bank, out Entry e) ? e.Source : null;

            /// <summary>Current bank -> source link map for the open project.</summary>
            public static Dictionary<string, string> Map()
            {
                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in Cached()) result[kv.Key] = kv.Value.Source;
                return result;
            }

            private static bool WouldCycle(Dictionary<string, Entry> links, string bank, string source)
            {
                string cur = source;
                var seen = new HashSet<string>(StringComparer.Ordinal) { bank };
                while (cur != null)
                {
                    if (!seen.Add(cur)) return true;
                    cur = links != null && links.TryGetValue(cur, out Entry e) ? e.Source : null;
                }
                return false;
            }

            private static void CopyBank(KanimModel.Bank dst, KanimModel.Bank src)
            {
                dst.Rate = src.Rate;
                dst.Frames = new List<KanimModel.Frame>(src.Frames.Count);
                foreach (KanimModel.Frame f in src.Frames) dst.Frames.Add(f.Clone());
            }

            /// <summary>Runs inside <see cref="Save"/> BEFORE <see cref="Icon.Refresh"/>: unlinks any bank edited directly
            /// (hash mismatch or keys added, unless <paramref name="preserveLinks"/> is set for global symbol ops) or whose
            /// source is missing, then re-copies each remaining linked bank from its source and refreshes its stored hash.</summary>
            internal static void Refresh(Doc d, bool preserveLinks)
            {
                if (d.Links == null || d.Links.Count == 0) return;
                var names = d.Links.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
                var toCopy = new List<(string bankName, KanimModel.Bank bank, KanimModel.Bank src, string srcName, string prevHash)>();
                foreach (string bankName in names)
                {
                    Entry entry = d.Links[bankName];
                    KanimModel.Bank bank = d.Anim.Banks.FirstOrDefault(b => b.Name == bankName);
                    if (bank == null)
                    {
                        d.Links.Remove(bankName);
                        LiveLog.Write($"LIVEDEV-STUDIO unlinked {bankName} (bank removed)");
                        continue;
                    }
                    KanimModel.Bank src = d.Anim.Banks.FirstOrDefault(b => b.Name == entry.Source);
                    if (src == null || bankName == entry.Source || bankName == "ui" || entry.Source == "ui")
                    {
                        d.Links.Remove(bankName);
                        LiveLog.Write($"LIVEDEV-STUDIO unlinked {bankName} (source {entry.Source} missing)");
                        continue;
                    }
                    if (!preserveLinks)
                    {
                        bool hasKeys = (d.Keys?.Of(bankName)?.Count ?? 0) > 0;
                        bool edited = Hash(bank) != entry.Hash;
                        if (hasKeys || edited)
                        {
                            d.Links.Remove(bankName);
                            string why = hasKeys && !edited ? "keys" : "edited";
                            LiveLog.Write($"LIVEDEV-STUDIO unlinked {bankName} ({why})");
                            continue;
                        }
                    }
                    toCopy.Add((bankName, bank, src, entry.Source, entry.Hash));
                }
                int refreshed = 0;
                foreach (var item in toCopy)
                {
                    string srcHash = Hash(item.src);
                    if (srcHash != item.prevHash || Hash(item.bank) != srcHash || preserveLinks)
                    {
                        CopyBank(item.bank, item.src);
                        string h = Hash(item.bank);
                        d.Links[item.bankName] = new Entry { Source = item.srcName, Hash = h };
                        refreshed++;
                    }
                }
                if (refreshed > 0)
                {
                    d.Anim.MaxVisSymbolFrames = Math.Max(d.Anim.MaxVisSymbolFrames, d.Anim.MostElementsInAFrame);
                    LiveLog.Write($"LIVEDEV-STUDIO links refreshed n={refreshed}");
                }
            }

            /// <summary>Default source bank to offer for "Follow &lt;source&gt;" on the selected bank (prefers "idle", else
            /// first drawn non-ui unlinked bank; null when no valid source exists or the selected bank is "ui").</summary>
            public static string DefaultSource()
            {
                string selected = PreviewBank;
                if (Name == null || string.IsNullOrEmpty(selected) || selected == "ui") return null;
                if (!PeekCache.Get(out PeekCache.Doc d)) return null;
                Dictionary<string, Entry> links = Cached();
                KanimModel.Bank idle = d.Anim.Banks.FirstOrDefault(b => b.Name == "idle");
                if (idle != null && selected != "idle" && !WouldCycle(links, selected, "idle")) return "idle";
                KanimModel.Bank other = d.Anim.Banks.FirstOrDefault(b => b.Name != selected && b.Name != "ui" && !links.ContainsKey(b.Name) && !WouldCycle(links, selected, b.Name));
                return other?.Name;
            }

            /// <summary>Links <paramref name="bank"/> to <paramref name="source"/>: copies <paramref name="source"/> now,
            /// clears any keys on <paramref name="bank"/>, writes the link and saves.</summary>
            public static string Follow(string bank, string source)
            {
                if (string.IsNullOrEmpty(bank) || string.IsNullOrEmpty(source)) return Done("link: pick a bank and source");
                if (bank == "ui" || source == "ui") return Done("link: bank ui is managed by the build menu icon");
                if (bank == source) return Done("link: a bank cannot follow itself");
                return Edit($"link {bank} -> {source}", d =>
                {
                    KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
                    KanimModel.Bank src = d.Anim.Banks.FirstOrDefault(x => x.Name == source);
                    if (b == null) return "no bank " + bank;
                    if (src == null) return "no bank " + source;
                    if (WouldCycle(d.Links, bank, source)) return $"linking {bank} -> {source} would form a cycle";
                    CopyBank(b, src);
                    d.Keys.Banks.RemoveAll(k => k.bank == bank);
                    loopInWorld.Remove(bank);
                    d.Links[bank] = new Entry { Source = source, Hash = Hash(b) };
                    d.Anim.MaxVisSymbolFrames = Math.Max(d.Anim.MaxVisSymbolFrames, d.Anim.MostElementsInAFrame);
                    LiveLog.Write($"LIVEDEV-STUDIO linked {bank} -> {source}");
                    d.Note = $"{bank} follows {source}";
                    return null;
                });
            }

            /// <summary>Stops <paramref name="bank"/> from following its source bank, keeping its current frames.</summary>
            public static string Unlink(string bank)
            {
                if (string.IsNullOrEmpty(bank)) return Done("unlink: no bank selected");
                return Edit($"unlink {bank}", d =>
                {
                    if (d.Links == null || !d.Links.Remove(bank)) return $"bank {bank} is not linked";
                    LiveLog.Write($"LIVEDEV-STUDIO unlinked {bank} (manual)");
                    d.Note = $"{bank} unlinked";
                    return null;
                });
            }

            private static bool IsEmptyOrZeroBounds(KanimModel.Build build, KanimModel.Bank b)
            {
                if (b.Frames.Count == 0) return true;
                foreach (KanimModel.Frame f in b.Frames)
                {
                    if (f.Elements.Count == 0) continue;
                    if (f.W <= 0f && f.H <= 0f) continue;
                    bool anyDrawn = false;
                    foreach (KanimModel.Element e in f.Elements)
                    {
                        KanimModel.SymbolFrame sf = KanimCreate.SymbolFrameOf(build, e.Symbol, e.Frame);
                        if (sf != null && sf.W > 0f && sf.H > 0f) { anyDrawn = true; break; }
                    }
                    if (anyDrawn) return false;
                }
                return true;
            }

            /// <summary>Manual migration check (old projects are never silently relinked on open):
            /// true when a building project has unlinked empty/zero-bound banks while "idle" has elements.</summary>
            public static bool HasStaleEmptyBanks()
            {
                if (Name == null || ModRoot == null || Keyed.BuildingOf() == null) return false;
                if (!PeekCache.Get(out PeekCache.Doc d)) return false;
                KanimModel.Bank idle = d.Anim.Banks.FirstOrDefault(b => b.Name == "idle");
                if (idle == null || !idle.Frames.Any(f => f.Elements.Count > 0)) return false;
                Dictionary<string, Entry> links = Cached();
                foreach (KanimModel.Bank b in d.Anim.Banks)
                {
                    if (b.Name == "idle" || b.Name == "ui" || links.ContainsKey(b.Name)) continue;
                    if (IsEmptyOrZeroBounds(d.Build, b)) return true;
                }
                return false;
            }

            /// <summary>Manual migration action: links every empty/zero-bound unlinked bank (except "idle" and "ui") to
            /// "idle" and copies "idle" into them immediately.</summary>
            public static string RelinkEmptyToIdle() =>
                Edit("relink empty banks to idle", d =>
                {
                    KanimModel.Bank idle = d.Anim.Banks.FirstOrDefault(b => b.Name == "idle");
                    if (idle == null || !idle.Frames.Any(f => f.Elements.Count > 0)) return "bank idle has no elements";
                    var relinked = new List<string>();
                    foreach (KanimModel.Bank b in d.Anim.Banks)
                    {
                        if (b.Name == "idle" || b.Name == "ui" || d.Links.ContainsKey(b.Name)) continue;
                        if (!IsEmptyOrZeroBounds(d.Build, b)) continue;
                        CopyBank(b, idle);
                        d.Keys.Banks.RemoveAll(k => k.bank == b.Name);
                        d.Links[b.Name] = new Entry { Source = "idle", Hash = Hash(b) };
                        LiveLog.Write($"LIVEDEV-STUDIO linked {b.Name} -> idle");
                        relinked.Add(b.Name);
                    }
                    if (relinked.Count == 0) return "no empty banks to relink";
                    d.Anim.MaxVisSymbolFrames = Math.Max(d.Anim.MaxVisSymbolFrames, d.Anim.MostElementsInAFrame);
                    d.Note = $"relinked {relinked.Count} bank(s) ({string.Join(", ", relinked)}) -> idle";
                    return null;
                });
        }

        /// <summary>
        /// The build-menu icon uses frame 0 of symbol ui (Def.GetSpriteFromKAnimFile).
        /// The setting in livedev-keys/name.icon is either frame=bank:n, which composites that frame into ui
        /// at every save, or own, which keeps an independent image. The ui bank draws only the ui symbol,
        /// so opening it displays the icon and allows painting in own mode. Element 0 is in front:
        /// the batch mesh maps quad j to element maxVisibleSymbols - 1 - j and draws the last element first.
        /// </summary>
        public static class Icon
        {
            public const int MaxSide = 256;

            public static string PathOf(string modRoot, string name) =>
                string.IsNullOrEmpty(modRoot) || string.IsNullOrEmpty(name) ? null : Path.Combine(Path.Combine(modRoot, KanimInterp.SidecarDir), name + ".icon");

            public static string SettingPath() => PathOf(ModRoot, Name);

            /// <summary>"frame=bank:n", "own", or null (the cut Make it a building made, never refreshed).</summary>
            public static string Setting()
            {
                string p = SettingPath();
                if (p == null || !File.Exists(p)) return null;
                string l = File.ReadAllLines(p).Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0 && !x.StartsWith("#", StringComparison.Ordinal));
                return string.IsNullOrEmpty(l) ? null : l;
            }

            /// <summary>The mode for the Export dialog.</summary>
            public static string Describe()
            {
                string m = Setting();
                if (m == "own") return "its own image (paint it in the ui animation)";
                if (m != null && ParseFrame(m, out string b, out int n)) return $"frame {n + 1} of {b} (redrawn at every save)";
                return "cut from the first layer when it became a building";
            }

            private static bool ParseFrame(string m, out string bank, out int frame)
            {
                bank = null; frame = 0;
                if (m == null || !m.StartsWith("frame=", StringComparison.Ordinal)) return false;
                int c = m.LastIndexOf(':');
                if (c <= 6 || !int.TryParse(m.Substring(c + 1), out frame) || frame < 0) return false;
                bank = m.Substring(6, c - 6);
                return true;
            }

            internal static void Write(string m)
            {
                string p = SettingPath();
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                if (Kanim2Save.SourceOf(Name) != null) History.RecordKanim2(p, Name, Preview);
                KanimBackup.Before(p);
                File.WriteAllText(p, "# studio build menu icon: frame=<bank>:<frame from 0> (follows that frame) or own (its own image)\n" + m + "\n");
            }

            /// <summary>Export > Icon: use frame <paramref name="frame"/> of <paramref name="bank"/> (the canvas one).</summary>
            public static string UseFrame(string bank, int frame)
            {
                if (string.IsNullOrEmpty(bank) || bank == "ui") return Done("icon: pick a frame of another animation than ui first");
                return Edit($"icon from {bank} frame {frame + 1}", d =>
                {
                    KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
                    if (b == null || b.Frames.Count == 0) return "no bank " + bank;
                    Write("frame=" + bank + ":" + Math.Min(frame, b.Frames.Count - 1));
                    return null; // Save composites it (Refresh)
                });
            }

            /// <summary>Export > Icon: its own image. The ui symbol keeps its pixels (a first one is the canvas frame), bank
            /// ui draws it, and the canvas opens bank ui to paint it.</summary>
            public static string UseOwn()
            {
                string bank = PreviewBank;
                int frame = Math.Max(0, KanimScrub.Frame);
                string r = Edit("own icon image", d =>
                {
                    if (KanimCreate.Find(d.Build, "ui") == null)
                    {
                        KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == bank && x.Name != "ui")
                            ?? d.Anim.Banks.FirstOrDefault(x => x.Name != "ui" && x.Frames.Any(f => f.Elements.Count > 0));
                        if (b == null) return "nothing drawn yet to start the icon from";
                        string why = Compose(d, b, Math.Min(frame, b.Frames.Count - 1));
                        if (why != null) return why;
                    }
                    else UiBank(d);
                    Write("own");
                    PreviewBank = "ui";
                    return null;
                });
                return r;
            }

            /// <summary>From Save: a frame-mode icon is composited again from its frame, so every edit reaches it.</summary>
            internal static string Refresh(Doc d)
            {
                string m;
                try { m = Setting(); } catch (Exception ex) { return "icon setting unreadable: " + ex.Message; }
                if (!ParseFrame(m, out string bank, out int n)) return null;
                KanimModel.Bank b = d.Anim.Banks.FirstOrDefault(x => x.Name == bank);
                if (b == null || b.Frames.Count == 0) return "icon frame's bank " + bank + " is gone; the icon was kept";
                return Compose(d, b, Math.Min(n, b.Frames.Count - 1));
            }

            /// <summary>After a paint save (KanimPaint.Save writes the page itself): a frame-mode icon is redrawn.</summary>
            public static void Follow(string kanim)
            {
                try
                {
                    if (kanim == null || kanim != Name || !ParseFrame(Setting(), out _, out _)) return;
                    Edit("icon follows its frame", d => null);
                }
                catch (Exception ex) { LiveLog.Write("LIVEDEV-KANIM-STUDIO icon follow: " + ex); }
            }

            /// <summary>Frame <paramref name="fi"/> of <paramref name="b"/> drawn into the ui symbol (back to front, the
            /// elements' colour alpha applied, ui elements skipped, at most MaxSide pixels a side), and bank ui set to it.</summary>
            internal static string Compose(Doc d, KanimModel.Bank b, int fi)
            {
                KanimModel.Frame fr = b.Frames[fi];
                int ui = KanimModel.Hash("ui");
                var parts = new List<(KanimModel.Element e, KanimModel.SymbolFrame sf, KanimAtlas.Rect pr)>();
                float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                foreach (KanimModel.Element e in fr.Elements)
                {
                    if (e.Symbol == ui) continue;
                    KanimModel.Symbol sym = d.Build.Symbols.FirstOrDefault(sy => sy.Hash == e.Symbol);
                    if (sym == null || sym.Frames.Count == 0) continue;
                    KanimModel.SymbolFrame sf = sym.Frames.LastOrDefault(x => x.SourceFrameNum <= e.Frame) ?? sym.Frames[0];
                    if (sf.ImageIdx != 0 || sf.W <= 0 || sf.H <= 0) continue;
                    KanimAtlas.Rect pr = KanimAtlas.PixelRect(sf, d.Page.W, d.Page.H);
                    if (pr.W < 1 || pr.H < 1) continue;
                    parts.Add((e, sf, pr));
                    foreach (var (cx, cy) in new[] { (-0.5f, -0.5f), (0.5f, -0.5f), (0.5f, 0.5f), (-0.5f, 0.5f) })
                    {
                        float lx = sf.X + cx * sf.W, ly = sf.Y + cy * sf.H;
                        float wx = e.M00 * lx + e.M01 * ly + e.M02, wy = e.M10 * lx + e.M11 * ly + e.M12;
                        minX = Math.Min(minX, wx); maxX = Math.Max(maxX, wx); minY = Math.Min(minY, wy); maxY = Math.Max(maxY, wy);
                    }
                }
                if (parts.Count == 0) return $"frame {fi + 1} of {b.Name} draws nothing";
                float step = Math.Max(KanimAtlas.UnitsPerPixel, Math.Max(maxX - minX, maxY - minY) / MaxSide);
                int w = Math.Max(1, (int)Math.Ceiling((maxX - minX) / step)), h = Math.Max(1, (int)Math.Ceiling((maxY - minY) / step));
                var acc = new float[w * h * 4];
                for (int k = parts.Count - 1; k >= 0; k--)
                {
                    var (e, sf, pr) = parts[k];
                    float det = e.M00 * e.M11 - e.M01 * e.M10;
                    if (Math.Abs(det) < 1e-9f) continue;
                    float alpha = Math.Max(0f, Math.Min(1f, e.A * e.R));
                    float bx = sf.X - sf.W / 2f, by = sf.Y - sf.H / 2f;
                    for (int y = 0; y < h; y++)
                        for (int x = 0; x < w; x++)
                        {
                            float wx = minX + (x + 0.5f) * step - e.M02, wy = minY + (y + 0.5f) * step - e.M12;
                            float lx = (e.M11 * wx - e.M01 * wy) / det - bx, ly = (-e.M10 * wx + e.M00 * wy) / det - by;
                            if (lx < 0 || ly < 0 || lx >= sf.W || ly >= sf.H) continue;
                            int px = pr.X + Math.Min(pr.W - 1, (int)(lx / sf.W * pr.W)), py = pr.Y + Math.Min(pr.H - 1, (int)(ly / sf.H * pr.H));
                            int si = (py * d.Page.W + px) * 4, oi = (y * w + x) * 4;
                            float sa = d.Page.Rgba[si + 3] / 255f * alpha;
                            if (sa <= 0f) continue;
                            float da = acc[oi + 3], oa = sa + da * (1f - sa);
                            for (int c = 0; c < 3; c++)
                                acc[oi + c] = (d.Page.Rgba[si + c] / 255f * sa + acc[oi + c] * da * (1f - sa)) / oa;
                            acc[oi + 3] = oa;
                        }
                }
                var rgba = new byte[w * h * 4];
                for (int i = 0; i < rgba.Length; i++) rgba[i] = (byte)Math.Round(Math.Max(0f, Math.Min(1f, acc[i])) * 255f);
                KanimModel.Symbol uiSym = KanimCreate.Find(d.Build, "ui");
                if (uiSym == null)
                {
                    string why = KanimCreate.AddSymbol(d.Build, d.Anim, "ui", w * KanimAtlas.UnitsPerPixel, h * KanimAtlas.UnitsPerPixel, 0);
                    if (why != null) return why;
                    uiSym = KanimCreate.Find(d.Build, "ui");
                }
                KanimModel.SymbolFrame f0 = uiSym.Frames[0];
                f0.ImageIdx = 0;
                string note = d.Note;
                string w2 = Placed(d, f0, w, h, rgba);
                if (w2 != null) return w2;
                d.Note = note;
                f0.X = (minX + maxX) / 2f; f0.Y = (minY + maxY) / 2f;
                UiBank(d);
                return null;
            }

            /// <summary>Bank ui: one frame drawing only the ui symbol's frame 0, where it sits.</summary>
            internal static void UiBank(Doc d)
            {
                KanimModel.Symbol uiSym = KanimCreate.Find(d.Build, "ui");
                if (uiSym == null || uiSym.Frames.Count == 0) return;
                KanimModel.SymbolFrame f0 = uiSym.Frames[0];
                KanimModel.Bank old = d.Anim.Banks.FirstOrDefault(x => x.Name == "ui");
                var nb = new KanimModel.Bank { Name = "ui", RootSymbol = KanimModel.Hash("ui"), Rate = old != null && old.Rate > 0 ? old.Rate : 30f };
                var fr = new KanimModel.Frame { X = f0.X, Y = f0.Y, W = f0.W, H = f0.H };
                int h = KanimModel.Hash("ui");
                fr.Elements.Add(new KanimModel.Element { Symbol = h, Frame = 0, Folder = h, A = 1f, B = 1f, G = 1f, R = 1f, M00 = 1f, M11 = 1f, Order = 0 });
                nb.Frames.Add(fr);
                int at = old != null ? d.Anim.Banks.IndexOf(old) : -1;
                if (at >= 0) d.Anim.Banks[at] = nb; else d.Anim.Banks.Add(nb);
                KanimCreate.Name(d.Anim.Hashes, "ui");
            }
        }

        /// <summary>The read-only build + anim the panels query (ElementPose, FrameElements), parsed once per file change.
        /// Load re-read both files and decoded the atlas PNG on every call; the layer list asks once per row, so one
        /// layer switch decoded the PNG ~15 times (Layers.Sync 1.8-1.9 s, STUDIO-SLOW). Never handed to an
        /// edit: Edit still Loads a fresh Doc, and Save drops this cache.</summary>
        internal static class PeekCache
        {
            internal sealed class Doc { public KanimModel.Build Build; public KanimModel.Anim Anim; }
            private static Doc doc;
            private static string stamp;

            public static void Drop() { doc = null; stamp = null; }

            public static bool Get(out Doc d)
            {
                d = null;
                if (Kanim2Save.SourceOf(Name) != null)
                {
                    var file = Assets.GetAnim(Name + "_kanim");
                    if (file?.mod == null) return false;
                    if (KanimModel.ReadBuild(file.mod.build, out KanimModel.Build b) != null || KanimModel.ReadAnim(file.mod.anim, out KanimModel.Anim a) != null) return false;
                    d = new Doc { Build = b, Anim = a }; return true;
                }
                if (Folder == null || !Directory.Exists(Folder)) return false;
                string[] files = Directory.GetFiles(Folder).Where(f => !Path.GetFileName(f).StartsWith("._", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal).ToArray();
                string bp = files.FirstOrDefault(f => f.EndsWith("_build.bytes", StringComparison.Ordinal));
                string ap = files.FirstOrDefault(f => f.EndsWith("_anim.bytes", StringComparison.Ordinal));
                if (bp == null || ap == null) return false;
                var bi = new FileInfo(bp); var ai = new FileInfo(ap);
                string now = bp + "|" + bi.LastWriteTimeUtc.Ticks + "|" + bi.Length + "|" + ap + "|" + ai.LastWriteTimeUtc.Ticks + "|" + ai.Length;
                if (doc != null && now == stamp) { d = doc; return true; }
                if (KanimModel.ReadBuild(File.ReadAllBytes(bp), out KanimModel.Build build) != null) return false;
                if (KanimModel.ReadAnim(File.ReadAllBytes(ap), out KanimModel.Anim anim) != null) return false;
                doc = new Doc { Build = build, Anim = anim };
                stamp = now;
                d = doc;
                return true;
            }
        }

        private static string LoadKanim2(out Doc d)
        {
            d = null;
            string path = Kanim2Save.SourceOf(Name);
            var file = Assets.GetAnim(Name + "_kanim");
            if (path == null || file?.mod == null) return "KANIM2 generation unavailable";
            var doc = Kanim2Schema.Parse(File.ReadAllText(path), new List<Kanim2Diagnostic>());
            if (doc == null || doc.Pages.Count != 1) return "studio canvas needs one keep page";
            string pp = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path), doc.Pages[0]));
            string why = KanimModel.ReadBuild(file.mod.build, out KanimModel.Build build);
            if (why != null) return why;
            why = KanimModel.ReadAnim(file.mod.anim, out KanimModel.Anim anim);
            if (why != null) return why;
            why = Decode(File.ReadAllBytes(pp), out KanimAtlas.Page page);
            if (why != null) return why;
            KanimInterp.Keys keys = null;
            string sp = KanimInterp.SidecarPath(ModRoot, Name);
            if (File.Exists(sp) && (why = KanimInterp.Read(File.ReadAllText(sp), out keys)) != null) return why;
            d = new Doc { Build = build, Anim = anim, Page = page, PagePath = pp, Keys = keys ?? new KanimInterp.Keys { Kanim = Name }, Links = Links.Load(ModRoot, Name) };
            return null;
        }

        private static string Load(out Doc d)
        {
            if (Kanim2Save.SourceOf(Name) != null) return LoadKanim2(out d);
            d = null;
            string[] files = Directory.GetFiles(Folder).Where(f => !Path.GetFileName(f).StartsWith("._", StringComparison.Ordinal)).OrderBy(f => f, StringComparer.Ordinal).ToArray();
            string bp = files.FirstOrDefault(f => f.EndsWith("_build.bytes", StringComparison.Ordinal));
            string ap = files.FirstOrDefault(f => f.EndsWith("_anim.bytes", StringComparison.Ordinal));
            string pp = files.FirstOrDefault(f => f.EndsWith(".png", StringComparison.Ordinal));
            if (bp == null || ap == null || pp == null) return "the folder needs *_build.bytes, *_anim.bytes and a .png: " + Folder;
            string why = KanimModel.ReadBuild(File.ReadAllBytes(bp), out KanimModel.Build build);
            if (why != null) return "build.bytes: " + why;
            why = KanimModel.ReadAnim(File.ReadAllBytes(ap), out KanimModel.Anim anim);
            if (why != null) return "anim.bytes: " + why;
            why = Decode(File.ReadAllBytes(pp), out KanimAtlas.Page page);
            if (why != null) return Path.GetFileName(pp) + ": " + why;
            KanimInterp.Keys keys = null;
            string sp = KanimInterp.SidecarPath(ModRoot, Name);
            if (File.Exists(sp) && (why = KanimInterp.Read(File.ReadAllText(sp), out keys)) != null) return why;
            d = new Doc { Build = build, Anim = anim, Page = page, BuildPath = bp, AnimPath = ap, PagePath = pp, Keys = keys ?? new KanimInterp.Keys { Kanim = Name }, Links = Links.Load(ModRoot, Name) };
            return null;
        }

        private static string Save(Doc d, string what, bool preserveLinks = false)
        {
            if (converting) return "conversion in progress";
            PeekCache.Drop();
            Links.DropCache();
            if (d.Links == null) d.Links = new Dictionary<string, Links.Entry>(StringComparer.Ordinal);
            // Refresh linked banks BEFORE Icon.Refresh so "ui" stays owned by Icon.Compose.
            Links.Refresh(d, preserveLinks);
            string iconWhy = Icon.Refresh(d);
            if (iconWhy != null) d.Note = (d.Note != null ? d.Note + "; " : "") + "icon: " + iconWhy;
            byte[] png;
            try { png = Encode(d.Page); }
            catch (Exception ex) { return Done(what + ": png encode failed: " + ex.Message); }
            if (Kanim2Save.SourceOf(Name) != null)
            {
                string err = Kanim2Save.SaveCanvas(Name, Preview, KanimModel.WriteBuild(d.Build), KanimModel.WriteAnim(d.Anim), png);
                if (err != null) return Done(err);
                string keysPath = KanimInterp.SidecarPath(ModRoot, Name);
                if (d.Keys.Banks.Count > 0 || File.Exists(keysPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(keysPath));
                    History.RecordKanim2(keysPath, Name, Preview);
                    KanimBackup.Before(keysPath);
                    File.WriteAllText(keysPath, KanimInterp.Write(d.Keys));
                }
                string linksPath = Links.PathOf(ModRoot, Name);
                if (linksPath != null && (d.Links.Count > 0 || File.Exists(linksPath)))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(linksPath));
                    History.RecordKanim2(linksPath, Name, Preview);
                    KanimBackup.Before(linksPath);
                    File.WriteAllText(linksPath, Links.Format(d.Links));
                }
                Links.DropCache();
                return Ok("saved " + what + " to KANIM2");
            }
            Replace(d.BuildPath, KanimModel.WriteBuild(d.Build));
            Replace(d.AnimPath, KanimModel.WriteAnim(d.Anim));
            Replace(d.PagePath, png);
            string sidecar = KanimInterp.SidecarPath(ModRoot, Name);
            if (d.Keys.Banks.Count > 0 || File.Exists(sidecar))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(sidecar));
                KanimBackup.Before(sidecar);
                File.WriteAllText(sidecar, KanimInterp.Write(d.Keys));
            }
            string linkSidecar = Links.PathOf(ModRoot, Name);
            if (linkSidecar != null && (d.Links.Count > 0 || File.Exists(linkSidecar)))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(linkSidecar));
                KanimBackup.Before(linkSidecar);
                File.WriteAllText(linkSidecar, Links.Format(d.Links));
            }
            Links.DropCache();

            string gen = "studio" + (++generation);
            string staged = KanimReloader.StageDir(Name, gen);
            Directory.CreateDirectory(staged);
            foreach (string f in new[] { d.BuildPath, d.AnimPath, d.PagePath })
                File.Copy(f, Path.Combine(staged, Path.GetFileName(f)), overwrite: true);
            string verdict = KanimReloader.Reload(Name, gen, fresh: true, born: true).Text;
            if (verdict.IndexOf("\"ok\":true", StringComparison.Ordinal) < 0)
                return Done(what + ": saved, but the reload was refused: " + verdict);
            if (Preview != null && KanimScrub.Holds(Preview))
                KanimScrub.Rebind(Preview, Math.Min(KanimScrub.Frame, Preview.CurrentAnim != null ? Preview.CurrentAnim.numFrames - 1 : 0));
            else if (Preview == null && d.Build.Symbols.Count > 0)
                ShowPreview();
            else if (Preview != null && PreviewBank != null && Preview.CurrentAnim?.name != PreviewBank)
                Preview.Play(PreviewBank, KAnim.PlayMode.Loop);
            return Ok($"saved {what}{(d.Note != null ? " (" + d.Note + ")" : "")}: {d.Build.Symbols.Count} symbol(s), {d.Anim.Banks.Count} bank(s), page {d.Page.W}x{d.Page.H} ({gen})");
        }

        private static void Replace(string path, byte[] bytes)
        {
            string tmp = path + ".tmp";
            KanimBackup.Before(path);
            File.WriteAllBytes(tmp, bytes);
            File.Copy(tmp, path, overwrite: true);
            File.Delete(tmp);
        }

        private static string Placed(Doc d, KanimModel.SymbolFrame f, int pxW, int pxH, byte[] rgba)
        {
            KanimAtlas.Page page = d.Page;
            string why = KanimAtlas.Place(d.Build, ref page, 0, f, pxW, pxH, rgba, out bool grew, out KanimAtlas.Rect at);
            if (why != null) return why;
            d.Page = page;
            d.Note = $"placed {pxW}x{pxH} at {at}" + (grew ? $", page grew to {page.W}x{page.H}" : "");
            return null;
        }

        /// <summary>The pixels of an imported image (trimmed when asked), or a blank canvas of the given size.</summary>
        private static string Pixels(string png, bool trim, ref int pxW, ref int pxH, out byte[] rgba)
        {
            rgba = null;
            if (string.IsNullOrEmpty(png))
                return pxW < 1 || pxH < 1 ? "a blank canvas needs a size of at least 1x1" : null;
            if (!File.Exists(png)) return "no file " + png;
            string why = Decode(File.ReadAllBytes(png), out KanimAtlas.Page img);
            if (why != null) return why;
            if (trim && KanimAtlas.Trim(img.Rgba, img.W, img.H, out KanimAtlas.Rect r) && (r.W != img.W || r.H != img.H))
            {
                rgba = KanimAtlas.Crop(img.Rgba, img.W, r);
                pxW = r.W; pxH = r.H;
                return null;
            }
            rgba = img.Rgba; pxW = img.W; pxH = img.H;
            return null;
        }

        /// <summary>A PNG into a page, row 0 at the top (Unity's GetPixels32 runs from the bottom row).</summary>
        private static string Decode(byte[] png, out KanimAtlas.Page page)
        {
            page = null;
            Texture2D tex = KanimPaint.Decode(png);
            if (tex == null) return "not a readable PNG";
            try
            {
                Color32[] px = tex.GetPixels32();
                page = new KanimAtlas.Page(tex.width, tex.height);
                for (int y = 0; y < tex.height; y++)
                    for (int x = 0; x < tex.width; x++)
                    {
                        Color32 c = px[(tex.height - 1 - y) * tex.width + x];
                        int k = (y * tex.width + x) * 4;
                        page.Rgba[k] = c.r; page.Rgba[k + 1] = c.g; page.Rgba[k + 2] = c.b; page.Rgba[k + 3] = c.a;
                    }
                return null;
            }
            finally { UnityEngine.Object.Destroy(tex); }
        }

        private static byte[] Encode(KanimAtlas.Page page)
        {
            var tex = new Texture2D(page.W, page.H, TextureFormat.RGBA32, false);
            try
            {
                var px = new Color32[page.W * page.H];
                for (int y = 0; y < page.H; y++)
                    for (int x = 0; x < page.W; x++)
                    {
                        int k = (y * page.W + x) * 4;
                        px[(page.H - 1 - y) * page.W + x] = new Color32(page.Rgba[k], page.Rgba[k + 1], page.Rgba[k + 2], page.Rgba[k + 3]);
                    }
                tex.SetPixels32(px);
                tex.Apply(false);
                return KanimPaint.EncodeToPNG(tex);
            }
            finally { UnityEngine.Object.Destroy(tex); }
        }

        private static void ShiftKeys(Doc d, string bank, int at, int by)
        {
            List<int> keys = d.Keys.Of(bank);
            if (keys == null) return;
            var moved = new List<int>();
            foreach (int k in keys)
            {
                if (by > 0) moved.Add(k >= at ? k + 1 : k);         // inserted at: it and later frames move up
                else if (k != at) moved.Add(k > at ? k - 1 : k);    // removed at: its key goes with it
            }
            d.Keys.Set(bank, moved);
        }
    }
    /// <summary>Marks a building that shows the studio kanim (KanimStudio.OverrideBuilding) and keeps its bank
    /// playing: the building's state machine plays its own anims, which the studio kanim lacks, and a missing
    /// anim stops the controller (KAnimControllerBase.StartQueuedAnim: TriggerStop). A plain MonoBehaviour, so
    /// nothing of it is saved.</summary>
    public sealed class StudioOverride : MonoBehaviour
    {
        public static readonly HashSet<StudioOverride> Live = new HashSet<StudioOverride>();

        public KAnimFile[] Files;
        public string Anim;
        public KAnim.PlayMode Mode;
        public string Kanim;
        public string Bank;
        public int Replays;

        private KBatchedAnimController c;

        private void Awake() { c = GetComponent<KBatchedAnimController>(); Live.Add(this); }

        private void OnDestroy() => Live.Remove(this);

        private void LateUpdate()
        {
            if (c == null || KanimScrub.Holds(c)) return;
            string bank = KanimStudio.Name == Kanim && KanimStudio.PreviewBank != null ? KanimStudio.PreviewBank : Bank;
            if ((c.CurrentAnim == null || c.CurrentAnim.name != bank || c.IsStopped()) && c.HasAnimation(bank))
            {
                c.Play(bank, KAnim.PlayMode.Loop);
                Replays++;
            }
        }
    }

    /// <summary>Keeps the previous copy of a kanim file before any LiveDev write overwrites it. The copy goes to
    /// <c>&lt;mod&gt;/livedev-bak/&lt;kanim folder&gt;/&lt;yyyyMMdd-HHmmss&gt;/</c>, outside <c>anim/</c> like the keys
    /// sidecar, so the game never loads it; a save that writes the whole triplet lands in one stamp folder. The
    /// first copy within a second wins, so the folder holds the state from before that second's writes. The newest
    /// <see cref="Keep"/> stamps are kept per kanim.</summary>
    internal static class KanimBackup
    {
        internal const int Keep = 50;

        internal static void Before(string path)
        {
            KanimStudio.History.Record(path);
            try
            {
                if (!File.Exists(path)) return;
                string folder = Path.GetDirectoryName(path);
                string unix = folder.Replace('\\', '/');
                int at = unix.LastIndexOf("/anim/", StringComparison.Ordinal);
                if (at < 0) at = unix.LastIndexOf("/livedev-defs/", StringComparison.Ordinal); // a sidecar folder (layer masks)
                // kanim2: a kanim2 file's backup goes beside the mod's anim backups and ends in .bak, so the framework's
                // scan of the kanim2 folder (and its added folders, subfolders included) never reads it as a kanim2 file.
                bool kanim2 = Path.GetFileName(path).IndexOf(".kanim2.", StringComparison.OrdinalIgnoreCase) >= 0;
                if (at < 0 && kanim2) at = unix.LastIndexOf("/kanim2/", StringComparison.Ordinal);
                string modRoot = at >= 0 ? folder.Substring(0, at) : Path.GetDirectoryName(folder);
                string dir = Path.Combine(modRoot, "livedev-bak", Path.GetFileName(folder));
                string to = Path.Combine(dir, System.DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                Directory.CreateDirectory(to);
                string dest = Path.Combine(to, Path.GetFileName(path) + (kanim2 ? ".bak" : ""));
                if (!File.Exists(dest)) File.Copy(path, dest);
                DirectoryInfo[] stamps = new DirectoryInfo(dir).GetDirectories().OrderBy(d => d.Name, StringComparer.Ordinal).ToArray();
                for (int i = 0; i < stamps.Length - KanimStudioScreen.Options.Keep; i++) stamps[i].Delete(true);
            }
            catch (Exception ex)
            {
                LiveLog.Write("LIVEDEV-KANIM-BAK failed for " + path + ": " + ex.Message);
            }
        }
    }

    /// <summary>
    /// File > Copy from game...: a kanim the game loaded (a base-game building's, or any other)
    /// rebuilt as a KanimModel build + anim and one page, so the studio can write it into a mod.
    ///
    /// The raw bytes are gone by then: KAnimFile.FinalizeLoading nulls the anim and build TextAssets after the
    /// parse (Assembly-CSharp-firstpass KAnimFile), so the model is read back from what
    /// KGlobalAnimParser left in the batch group data, its inverse field by field:
    /// - symbol frame: bboxMin/Max = centre -/+ half size, uvMin/Max = (u, 1 - v) (KGlobalAnimParser.cs ParseBuildData),
    ///   buildImageIdx counts from the build's textureStartIdx (KBatchGroupData.AddNewBuildFile);
    /// - element: transform m00..m12 as stored, colour = multAlpha (the parser keeps only A * R).
    /// What the parser drops cannot come back: element folder (only "has a head" per frame survives), element
    /// flags and z order, the frame bounds (recomputed by KanimCreate.UpdateBounds) and elements whose symbol was
    /// missing. Names come from HashCache (the parser added every name table entry there).
    /// Pages: every texture of the build is read back from the GPU (game textures are not CPU readable) and laid
    /// side by side on one page, UVs remapped, because the studio edits page 0 only.
    /// </summary>
    public static class KanimImport
    {
        /// <summary>A loaded kanim by building ID (its def's first anim) or kanim name, with or without _kanim.</summary>
        public static KAnimFile Resolve(string source, out string how)
        {
            how = null;
            source = (source ?? "").Trim();
            if (source.Length == 0) return null;
            BuildingDef def = Assets.GetBuildingDef(source);
            if (def == null)
                foreach (BuildingDef d in Assets.BuildingDefs)
                    if (d != null && string.Equals(d.PrefabID, source, StringComparison.OrdinalIgnoreCase)) { def = d; break; }
            if (def != null && def.AnimFiles != null && def.AnimFiles.Length > 0 && def.AnimFiles[0] != null)
            {
                how = "building " + def.PrefabID;
                return def.AnimFiles[0];
            }
            string name = source.EndsWith("_kanim", StringComparison.Ordinal) ? source : source + "_kanim";
            KAnimFile f = Assets.GetAnim(name);
            if (f != null) how = "kanim " + name;
            return f;
        }

        /// <summary>The kanim name without _kanim (the last one, as KanimEdit.BaseName cuts).</summary>
        public static string BaseName(KAnimFile f)
        {
            string n = f.name ?? "";
            int i = n.LastIndexOf("_kanim", StringComparison.Ordinal);
            return i > 0 ? n.Substring(0, i) : n;
        }

        /// <summary>The model of <paramref name="file"/> under build name <paramref name="name"/>. Null on success, else why.</summary>
        public static string FromGame(KAnimFile file, string name, out KanimModel.Build build, out KanimModel.Anim anim, out KanimAtlas.Page page, out string note)
        {
            build = null; anim = null; page = null; note = null;
            KAnimFileData data = file.GetData();
            if (data == null || data.build == null) return "the game has no parsed build for " + file.name;
            KAnim.Build gb = data.build;
            KBatchGroupData bg = KAnimBatchManager.Instance().GetBatchGroupData(data.batchTag);
            KBatchGroupData ag = KAnimBatchManager.Instance().GetBatchGroupData(data.animBatchTag);
            if (bg == null || ag == null) return "no batch group data for " + file.name;
            HashCache names = HashCache.Get();
            int unnamed = 0, dropped = 0;

            // Pages: read back and laid side by side.
            List<Texture2D> texs = new List<Texture2D>();
            for (int i = 0; i < gb.textureCount; i++)
            {
                Texture2D t = bg.GetTexure(gb.textureStartIdx + i);
                if (t == null) return $"texture {i} of {file.name} is gone";
                texs.Add(t);
            }
            if (texs.Count == 0) return file.name + " has no texture";
            int totalW = 0, maxH = 0;
            var offX = new int[texs.Count];
            for (int i = 0; i < texs.Count; i++) { offX[i] = totalW; totalW += texs[i].width; maxH = Math.Max(maxH, texs[i].height); }
            page = new KanimAtlas.Page(KanimAtlas.Pow2(totalW), KanimAtlas.Pow2(maxH));
            for (int i = 0; i < texs.Count; i++)
            {
                byte[] rgba = ReadBack(texs[i]);
                if (rgba == null) return $"texture {i} of {file.name} could not be read back";
                KanimAtlas.Blit(page, offX[i], 0, texs[i].width, texs[i].height, rgba);
            }

            build = new KanimModel.Build { Version = 10, Name = name };
            var buildNames = new List<KanimModel.HashName>();
            foreach (KAnim.Build.Symbol s in gb.symbols)
            {
                int hash = s.hash.HashValue;
                var sym = new KanimModel.Symbol
                {
                    Hash = hash,
                    Path = s.path.HashValue != 0 ? s.path.HashValue : hash,
                    ColourChannel = s.colourChannel.HashValue,
                    Flags = s.flags,
                };
                for (int j = 0; j < s.numFrames; j++)
                {
                    KAnim.Build.SymbolFrameInstance fi = bg.GetSymbolFrameInstance(s.firstFrameIdx + j);
                    int img = fi.buildImageIdx - gb.textureStartIdx;
                    if (img < 0 || img >= texs.Count) img = 0;
                    Texture2D t = texs[img];
                    // UVs from the source texture to the merged page (v measured from the top, row 0 at the top).
                    float su = (float)t.width / page.W, sv = (float)t.height / page.H, ou = (float)offX[img] / page.W;
                    sym.Frames.Add(new KanimModel.SymbolFrame
                    {
                        SourceFrameNum = fi.sourceFrameNum,
                        Duration = fi.duration,
                        ImageIdx = 0,
                        X = (fi.bboxMin.x + fi.bboxMax.x) * 0.5f,
                        Y = (fi.bboxMin.y + fi.bboxMax.y) * 0.5f,
                        W = fi.bboxMax.x - fi.bboxMin.x,
                        H = fi.bboxMax.y - fi.bboxMin.y,
                        U1 = ou + fi.uvMin.x * su, V1 = (1f - fi.uvMin.y) * sv,
                        U2 = ou + fi.uvMax.x * su, V2 = (1f - fi.uvMax.y) * sv,
                    });
                }
                build.Symbols.Add(sym);
                if (!Named(buildNames, names, hash)) unnamed++;
                if (sym.Path != hash) Named(buildNames, names, sym.Path);
                if (sym.ColourChannel != 0) Named(buildNames, names, sym.ColourChannel);
            }
            build.Hashes = buildNames;

            anim = new KanimModel.Anim();
            var animNames = new List<KanimModel.HashName>();
            int head = KanimModel.Hash("head_anim");
            for (int a = 0; a < data.animCount; a++)
            {
                KAnim.Anim ga = data.GetAnim(a);
                if (ga == null) continue;
                var bank = new KanimModel.Bank { Name = ga.name, RootSymbol = ga.rootSymbol.HashValue, Rate = ga.frameRate };
                for (int f = 0; f < ga.numFrames; f++)
                {
                    var frame = new KanimModel.Frame();
                    if (ag.TryGetFrame(ga.firstFrameIdx + f, out KAnim.Anim.Frame gf))
                        for (int k = 0; k < gf.numElements; k++)
                        {
                            KAnim.Anim.FrameElement fe = ag.GetFrameElement(gf.firstElementIdx + k);
                            int sh = fe.symbol.HashValue;
                            if (!build.Symbols.Exists(s => s.Hash == sh)) { dropped++; continue; }
                            frame.Elements.Add(new KanimModel.Element
                            {
                                Symbol = sh,
                                Frame = fe.frame,
                                Folder = KanimStudio.FrameHasHead(gf) && k == 0 ? head : sh,
                                A = fe.multAlpha, B = 1f, G = 1f, R = 1f,
                                M00 = fe.transform.m00, M10 = fe.transform.m10,
                                M01 = fe.transform.m01, M11 = fe.transform.m11,
                                M02 = fe.transform.m02, M12 = fe.transform.m12,
                                Order = k,
                            });
                            Named(animNames, names, sh);
                        }
                    bank.Frames.Add(frame);
                }
                if (bank.RootSymbol != 0) Named(animNames, names, bank.RootSymbol);
                anim.Banks.Add(bank);
            }
            if (anim.Banks.Count == 0) return file.name + " has no banks";
            if (anim.Banks.Exists(b => b.Frames.Exists(fr => fr.Elements.Exists(e => e.Folder == head)))) KanimCreate.Name(animNames, "head_anim");
            anim.Hashes = animNames;
            anim.MaxVisSymbolFrames = Math.Max(data.maxVisSymbolFrames, anim.MostElementsInAFrame);
            KanimCreate.UpdateBounds(build, anim);
            note = $"{texs.Count} texture(s) -> one {page.W}x{page.H} page" +
                   (unnamed > 0 ? $", {unnamed} symbol(s) without a name in HashCache" : "") +
                   (dropped > 0 ? $", {dropped} element(s) of missing symbols dropped" : "");
            return null;
        }

        /// <summary>Adds the cached name of <paramref name="hash"/> to a name table; false when HashCache has none.</summary>
        private static bool Named(List<KanimModel.HashName> table, HashCache names, int hash)
        {
            string n = names.Get(hash);
            if (string.IsNullOrEmpty(n)) return false;
            if (!table.Exists(h => h.Hash == hash)) table.Add(new KanimModel.HashName(hash, n));
            return true;
        }

        /// <summary>A texture's pixels as RGBA, row 0 at the top: GetPixels32 when it is readable, else drawn into a
        /// render texture and read back (shipped kanim textures are GPU only).</summary>
        private static byte[] ReadBack(Texture2D t)
        {
            Color32[] px = null;
            Texture2D tmp = null;
            RenderTexture rt = null, was = RenderTexture.active;
            try
            {
                if (t.isReadable)
                {
                    try { px = t.GetPixels32(); } catch (Exception) { px = null; }
                }
                if (px == null)
                {
                    rt = RenderTexture.GetTemporary(t.width, t.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                    Graphics.Blit(t, rt);
                    RenderTexture.active = rt;
                    tmp = new Texture2D(t.width, t.height, TextureFormat.RGBA32, false);
                    tmp.ReadPixels(new Rect(0, 0, t.width, t.height), 0, 0, false);
                    tmp.Apply(false);
                    px = tmp.GetPixels32();
                }
                var rgba = new byte[t.width * t.height * 4];
                for (int y = 0; y < t.height; y++)
                    for (int x = 0; x < t.width; x++)
                    {
                        Color32 c = px[(t.height - 1 - y) * t.width + x];
                        int k = (y * t.width + x) * 4;
                        rgba[k] = c.r; rgba[k + 1] = c.g; rgba[k + 2] = c.b; rgba[k + 3] = c.a;
                    }
                return rgba;
            }
            catch (Exception ex)
            {
                LiveLog.Write("LIVEDEV-KANIM-STUDIO read back " + t.name + " failed: " + ex.Message);
                return null;
            }
            finally
            {
                RenderTexture.active = was;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (tmp != null) UnityEngine.Object.Destroy(tmp);
            }
        }
    }

}
