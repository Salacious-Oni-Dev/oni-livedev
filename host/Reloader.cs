using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using KMod;

namespace OniLiveDev
{
    /// <summary>
    /// Mode A, the main-thread half of a reload. The oni-dev CLI has already:
    ///   * built the mod (a failed build never gets this far, so a broken compile cannot replace
    ///     working code);
    ///   * run the guard against the BOOT DLL and refused pinned-type changes;
    ///   * renamed the assembly to "&lt;Name&gt;-ld&lt;N&gt;" and retargeted every pinned type to the
    ///     boot assembly, deleting the copy's own definitions of them;
    ///   * staged the bytes in staging/&lt;staticID&gt;/.
    /// This class then:
    ///   1. finds the KMod mod by staticID, and its Harmony, whose id IS staticID (KMod's loader gives each mod a Harmony id equal to its staticID);
    ///   2. checks the boot assembly's MVID against the one the CLI pinned against (a DLL rebuilt
    ///      on disk since boot would make every pin point at the wrong layout);
    ///   3. Assembly.Load(bytes): one leaked assembly per reload, by design (Mono cannot unload an assembly);
    ///   4. UnpatchAll(staticID), then Mode B's redirects (<see cref="ApplyRedirects"/>), then
    ///      PatchAll(copy) or the mod's own static OnLiveReload(Harmony). All or nothing: on any
    ///      exception the previous assembly is re-applied, redirects included, and the verdict is
    ///      ROLLED_BACK;
    ///   5. migrates statics from the previous assembly by name and exact type;
    ///   6. refreshes KMod's loaded_mod_data.dlls / patched_methods, so the crash dialog's
    ///      Manager.SearchForModsInStackTrace still attributes crashes to the mod;
    ///   7. answers with one JSON verdict and logs a LIVEDEV-VERDICT line.
    /// </summary>
    internal static class Reloader
    {
        public const string HookName = "OnLiveReload";
        public const string ResetAttribute = "LiveDevResetAttribute"; // matched by name: a static field that must NOT be carried over

        private sealed class ModState
        {
            public string StaticId;
            public Assembly Boot;
            public Assembly Active;
            public int Version;
            public int Leaked;
            public int Redirects;
            public string LastVerdict;
            public readonly List<string> History = new List<string>();
        }

        private static readonly Dictionary<string, ModState> states = new Dictionary<string, ModState>(StringComparer.Ordinal);

        // Mode B: boot method -> the clone in the active copy whose body it now runs. Read by Splice,
        // which Harmony re-runs whenever ANY patch on that method changes, so an entry must stay valid
        // for as long as the transpiler is live. Re-pointed on every apply (rollback included).
        private static readonly Dictionary<MethodBase, MethodInfo> splices = new Dictionary<MethodBase, MethodInfo>();
        private const string RedirectHolder = "<LiveDev>Redirects";
        private const string RedirectManifest = "LiveDev.Redirects.txt";
        private static string stagingRoot;
        private static bool resolverInstalled;

        public static void Init(string staging)
        {
            stagingRoot = staging;
            if (!resolverInstalled)
            {
                // A reloaded copy references its boot assembly by name ("LiveDevTest, Version=...").
                // Mono normally binds that to the already-loaded assembly. This handler makes it
                // explicit for the case where it does not (the boot came in through LoadFrom):
                // answer with the BOOT assembly, never a copy.
                AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
                {
                    string simple = new AssemblyName(args.Name).Name;
                    foreach (ModState s in states.Values)
                        if (s.Boot != null && s.Boot.GetName().Name == simple)
                            return s.Boot;
                    return null;
                };
                resolverInstalled = true;
            }
        }

        private static Mod FindMod(string staticId)
        {
            List<Mod> mods = Global.Instance?.modManager?.mods;
            return mods?.Find(m => m.staticID == staticId && m.loaded_mod_data != null);
        }

        private static ModState StateFor(Mod mod, out string refusal)
        {
            refusal = null;
            if (states.TryGetValue(mod.staticID, out ModState s))
                return s;
            ICollection<Assembly> dlls = mod.loaded_mod_data.dlls;
            if (dlls == null || dlls.Count != 1)
            {
                refusal = $"mod '{mod.staticID}' loaded {dlls?.Count ?? 0} DLLs; the v1 prototype supports exactly one";
                return null;
            }
            Assembly boot = dlls.First();
            s = new ModState { StaticId = mod.staticID, Boot = boot, Active = boot };
            states[mod.staticID] = s;
            ErrorCapture.Track(boot);
            return s;
        }

        private static MethodInfo FindHook(Assembly asm)
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
            foreach (Type t in types)
            {
                MethodInfo m = t.GetMethod(HookName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Harmony) }, null);
                if (m != null)
                    return m;
            }
            return null;
        }

        private static void Apply(Harmony harmony, Assembly asm)
        {
            MethodInfo hook = FindHook(asm);
            if (hook != null)
                hook.Invoke(null, new object[] { harmony });
            else
                harmony.PatchAll(asm);
        }

        /// <summary>
        /// Mode B, "splice". The CLI wrote, per changed boot method, a
        /// static clone of the new body into the copy's <c>&lt;LiveDev&gt;Redirects</c> type and a
        /// manifest row "token, declaring type, name, clone". Each boot method gets a Priority.First
        /// transpiler, owned by the mod's own Harmony (id = staticID), that swaps its body for the
        /// clone's instructions. The spliced body runs inside Harmony's replacement method, the same
        /// place `___field` injection reads private fields, so private and internal access needs no
        /// new assumption; and UnpatchAll(staticID) removes the redirects with the mod's patches.
        /// The boot assembly carries no manifest, so re-applying it (rollback to boot) redirects nothing.
        /// Returns the number of methods redirected.
        /// </summary>
        private static int ApplyRedirects(Harmony harmony, Assembly asm, Assembly boot)
        {
            string text;
            using (Stream st = asm.GetManifestResourceStream(RedirectManifest))
            {
                if (st == null)
                    return 0;
                using (var reader = new StreamReader(st))
                    text = reader.ReadToEnd();
            }
            Type holder = asm.GetType(RedirectHolder, false);
            var transpiler = new HarmonyMethod(typeof(Reloader).GetMethod(nameof(Splice), BindingFlags.NonPublic | BindingFlags.Static))
            {
                priority = Priority.First,
            };
            int n = 0;
            foreach (string row in text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = row.Split('\t');
                if (f.Length != 4)
                    throw new InvalidOperationException("bad redirect manifest row: " + row);
                int token = int.Parse(f[0], System.Globalization.NumberStyles.HexNumber);
                MethodBase original = boot.ManifestModule.ResolveMethod(token);
                if (original == null || original.Name != f[2] || original.DeclaringType?.FullName != f[1])
                    throw new InvalidOperationException($"redirect target {f[1]}.{f[2]} (token {f[0]}) resolves to {original?.DeclaringType?.FullName}.{original?.Name} in the boot assembly");
                MethodInfo clone = holder?.GetMethod(f[3], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (clone == null)
                    throw new InvalidOperationException("the copy has no redirect clone " + f[3]);
                splices[original] = clone;
                harmony.Patch(original, transpiler: transpiler);
                n++;
            }
            return n;
        }

        /// <summary>The redirect transpiler: the boot method's body becomes the clone's. Argument slots
        /// line up (the clone's `self` is the original's `this`), and the clone's locals and labels are
        /// declared in the replacement's own generator.</summary>
        private static IEnumerable<CodeInstruction> Splice(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase original)
        {
            if (original == null || !splices.TryGetValue(original, out MethodInfo clone))
                return instructions;
            return PatchProcessor.GetOriginalInstructions(clone, generator);
        }

        /// <summary>Everything one assembly contributes: its redirects, then its patches.</summary>
        private static int ApplyAll(Harmony harmony, Assembly asm, ModState s, Dictionary<string, double> ms, string key)
        {
            var sw = Stopwatch.StartNew();
            int n = ApplyRedirects(harmony, asm, s.Boot);
            ms[key + "redirect"] = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            Apply(harmony, asm);
            ms[key + "patch"] = sw.Elapsed.TotalMilliseconds;
            return n;
        }

        private static Json.Raw Verdict(ModState s, string staticId, string result, string reason, int version,
            int patches, int migrated, List<string> reset, Dictionary<string, double> ms, string copyName)
        {
            double total = ms.Values.Sum();
            string line = $"LIVEDEV-VERDICT mod={staticId} v={version} result={result} patches={patches} redirects={(s?.Redirects ?? 0)} migrated={migrated} reset={reset?.Count ?? 0} apply_ms={total:F1} leaked={(s?.Leaked ?? 0)} copy={copyName ?? "-"}" +
                          (reason != null ? " reason=\"" + reason.Replace("\"", "'").Replace("\n", " | ") + "\"" : "");
            LiveLog.Write(line);
            if (s != null)
            {
                s.LastVerdict = line;
                s.History.Add(line);
            }
            return Json.Obj(
                ("ok", result == "APPLIED"),
                ("result", result),
                ("mod", staticId),
                ("v", version),
                ("reason", reason),
                ("patches", patches),
                ("redirects", s?.Redirects ?? 0),
                ("migrated", migrated),
                ("reset", reset ?? new List<string>()),
                ("ms", Json.Obj(ms.Select(kv => (kv.Key, (object)Math.Round(kv.Value, 2))).ToArray())),
                ("apply_ms", Math.Round(total, 2)),
                ("leaked", s?.Leaked ?? 0),
                ("active", s?.Active?.GetName().Name),
                ("line", line));
        }

        public static Json.Raw Reload(string staticId, string file, string copyName, string bootMvid, string vText)
        {
            var ms = new Dictionary<string, double>();
            int.TryParse(vText ?? "0", out int version);
            if (string.IsNullOrEmpty(staticId) || string.IsNullOrEmpty(file) || string.IsNullOrEmpty(copyName) || string.IsNullOrEmpty(bootMvid))
                return Verdict(null, staticId ?? "?", "REFUSED", "missing mod/file/copy/boot_mvid", version, 0, 0, null, ms, copyName);
            if (file.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || !file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return Verdict(null, staticId, "REFUSED", "file must be a bare *.dll name inside staging/" + staticId, version, 0, 0, null, ms, copyName);

            Mod mod = FindMod(staticId);
            if (mod == null)
                return Verdict(null, staticId, "REFUSED", "no loaded mod with staticID '" + staticId + "' (is it enabled, and did its DLL load?)", version, 0, 0, null, ms, copyName);
            Harmony harmony = mod.loaded_mod_data.harmony;
            if (harmony == null || harmony.Id != staticId)
                return Verdict(null, staticId, "REFUSED", $"the mod's Harmony id is '{harmony?.Id}', expected '{staticId}'", version, 0, 0, null, ms, copyName);

            ModState s = StateFor(mod, out string refusal);
            if (s == null)
                return Verdict(null, staticId, "REFUSED", refusal, version, 0, 0, null, ms, copyName);

            string liveMvid = s.Boot.ManifestModule.ModuleVersionId.ToString();
            if (!string.Equals(liveMvid, bootMvid, StringComparison.OrdinalIgnoreCase))
                return Verdict(s, staticId, "REFUSED",
                    $"the boot assembly in this process (MVID {liveMvid}) is not the DLL the CLI pinned against ({bootMvid}); the mod's DLL on disk changed since ONI started. Restart ONI to apply. Previous version remains active.",
                    version, 0, 0, null, ms, copyName);

            // A mod that patches by hand in its own OnLoad cannot be reloaded by PatchAll alone:
            // re-running OnLoad would re-run its registrations. It must expose OnLiveReload, and
            // the hook must live in a NON-pinned static class: the CLI strips pinned types (the
            // UserMod2 subclass among them) out of the copy, so a hook declared there never
            // reaches it. Checked against the copy once it is loaded.
            string customOnLoadType = null;
            if (mod.loaded_mod_data.userMod2Instances != null &&
                mod.loaded_mod_data.userMod2Instances.TryGetValue(s.Boot, out UserMod2 um) && um != null)
            {
                MethodInfo onLoad = um.GetType().GetMethod("OnLoad", new[] { typeof(Harmony) });
                if (onLoad != null && onLoad.DeclaringType != typeof(UserMod2))
                    customOnLoadType = um.GetType().FullName;
            }

            string path = Path.Combine(Path.Combine(stagingRoot, staticId), file);
            var sw = Stopwatch.StartNew();
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception e)
            {
                return Verdict(s, staticId, "REFUSED", "cannot read " + path + ": " + e.Message, version, 0, 0, null, ms, copyName);
            }
            ms["read"] = sw.Elapsed.TotalMilliseconds;

            sw.Restart();
            Assembly copy;
            try { copy = Assembly.Load(bytes); }
            catch (Exception e)
            {
                ms["load"] = sw.Elapsed.TotalMilliseconds;
                return Verdict(s, staticId, "REFUSED", "Assembly.Load failed: " + e.Message + ". Previous version remains active.", version, 0, 0, null, ms, copyName);
            }
            s.Leaked++;
            if (copy.GetName().Name != copyName)
            {
                ms["load"] = sw.Elapsed.TotalMilliseconds;
                return Verdict(s, staticId, "REFUSED",
                    $"loaded '{copy.GetName().Name}', expected '{copyName}' (Mono returned an already-loaded assembly; the copy was not renamed). Previous version remains active.",
                    version, 0, 0, null, ms, copyName);
            }
            try { copy.GetTypes(); }
            catch (ReflectionTypeLoadException e)
            {
                ms["load"] = sw.Elapsed.TotalMilliseconds;
                string first = e.LoaderExceptions?.FirstOrDefault(x => x != null)?.Message ?? e.Message;
                return Verdict(s, staticId, "REFUSED", "the copy's types failed to load: " + first + ". Previous version remains active.", version, 0, 0, null, ms, copyName);
            }
            ms["load"] = sw.Elapsed.TotalMilliseconds;
            if (customOnLoadType != null && FindHook(copy) == null)
                return Verdict(s, staticId, "REFUSED",
                    $"{customOnLoadType} overrides OnLoad, so PatchAll alone may not reproduce its patches. Add a static {HookName}(Harmony) in a static class that is not the UserMod2 subclass; it applies the patches and must not re-register anything. Previous version remains active.",
                    version, 0, 0, null, ms, copyName);

            Assembly previous = s.Active;
            sw.Restart();
            int redirects;
            try
            {
                harmony.UnpatchAll(staticId);
                ms["unpatch"] = sw.Elapsed.TotalMilliseconds;
                redirects = ApplyAll(harmony, copy, s, ms, "");
            }
            catch (Exception e)
            {
                string reason = "applying the new copy threw: " + Unwrap(e);
                string result = "ROLLED_BACK";
                sw.Restart();
                try
                {
                    harmony.UnpatchAll(staticId);
                    s.Redirects = ApplyAll(harmony, previous, s, new Dictionary<string, double>(), ""); // timed as a whole by "rollback"
                    reason += $". Re-applied {previous.GetName().Name}; previous version remains active.";
                }
                catch (Exception e2)
                {
                    result = "BROKEN";
                    s.Redirects = 0;
                    reason += ". RE-APPLYING THE PREVIOUS VERSION ALSO THREW: " + Unwrap(e2) + ". The mod currently has NO patches; restart ONI.";
                }
                ms["rollback"] = sw.Elapsed.TotalMilliseconds;
                RefreshBooks(mod, s, result == "BROKEN" ? s.Boot : previous);
                return Verdict(s, staticId, result, reason, version, CountPatches(staticId), 0, null, ms, copyName);
            }

            sw.Restart();
            var reset = new List<string>();
            int migrated = MigrateStatics(previous, copy, reset);
            ms["statics"] = sw.Elapsed.TotalMilliseconds;

            s.Active = copy;
            s.Version = version;
            s.Redirects = redirects;
            sw.Restart();
            RefreshBooks(mod, s, copy);
            ms["books"] = sw.Elapsed.TotalMilliseconds;
            return Verdict(s, staticId, "APPLIED", null, version, CountPatches(staticId), migrated, reset, ms, copyName);
        }

        private static string Unwrap(Exception e)
        {
            while (e is TargetInvocationException && e.InnerException != null)
                e = e.InnerException;
            return e.GetType().Name + ": " + e.Message;
        }

        private static int CountPatches(string staticId)
        {
            int n = 0;
            foreach (MethodBase m in Harmony.GetAllPatchedMethods())
            {
                Patches info = Harmony.GetPatchInfo(m);
                if (info == null) continue;
                n += info.Prefixes.Count(p => p.owner == staticId) + info.Postfixes.Count(p => p.owner == staticId)
                   + info.Transpilers.Count(p => p.owner == staticId) + info.Finalizers.Count(p => p.owner == staticId);
            }
            return n;
        }

        /// <summary>
        /// Copies static field values from the previous assembly's types into the copy's types
        /// with the same full name, when the field has the same name and the SAME Type object.
        /// Types from the game, the BCL or the boot assembly (pinned types) are shared, so their
        /// values transfer. A field typed with a previous-copy-only type cannot: it goes into
        /// <paramref name="reset"/> and starts from its initializer. Compiler-generated fields
        /// ("&lt;...&gt;") are skipped silently: they hold lambda caches, not state.
        /// </summary>
        private static int MigrateStatics(Assembly from, Assembly to, List<string> reset)
        {
            int migrated = 0;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            foreach (Type t in to.GetTypes())
            {
                if (t.IsGenericTypeDefinition || t.Name.StartsWith("<", StringComparison.Ordinal))
                    continue;
                Type old = from.GetType(t.FullName, false);
                if (old == null || old == t)
                    continue;
                foreach (FieldInfo f in t.GetFields(flags))
                {
                    if (f.IsLiteral || f.Name.StartsWith("<", StringComparison.Ordinal))
                        continue;
                    if (f.GetCustomAttributes(false).Any(a => a.GetType().Name == ResetAttribute))
                    {
                        reset.Add(t.FullName + "." + f.Name + " (LiveDevReset)");
                        continue;
                    }
                    FieldInfo of = old.GetField(f.Name, flags);
                    if (of == null)
                        continue; // a new field: it starts from its initializer, as it should
                    if (of.FieldType != f.FieldType)
                    {
                        reset.Add($"{t.FullName}.{f.Name} (type {f.FieldType.Name} is a new copy-local type; value not carried)");
                        continue;
                    }
                    try
                    {
                        f.SetValue(null, of.GetValue(null));
                        migrated++;
                    }
                    catch (Exception e)
                    {
                        reset.Add($"{t.FullName}.{f.Name} ({e.GetType().Name}: {e.Message})");
                    }
                }
            }
            return migrated;
        }

        /// <summary>
        /// Rewrites KMod's per-mod books to the truth after a reload: the DLLs that now carry the
        /// mod's code, and the methods its Harmony owns (the same query KMod's loader runs at boot).
        /// </summary>
        private static void RefreshBooks(Mod mod, ModState s, Assembly active)
        {
            LoadedModData data = mod.loaded_mod_data;
            var dlls = new HashSet<Assembly> { s.Boot };
            dlls.Add(active);
            data.dlls = dlls;
            data.patched_methods = data.harmony.GetPatchedMethods()
                .Where(m => Harmony.GetPatchInfo(m).Owners.Contains(s.StaticId))
                .ToList();
        }

        public static Json.Raw Status()
        {
            var tracked = states.Values.Select(s => Json.Obj(
                ("mod", s.StaticId),
                ("boot", s.Boot.GetName().Name),
                ("boot_mvid", s.Boot.ManifestModule.ModuleVersionId.ToString()),
                ("active", s.Active.GetName().Name),
                ("v", s.Version),
                ("leaked", s.Leaked),
                ("last", s.LastVerdict))).ToList();
            List<Mod> mods = Global.Instance?.modManager?.mods ?? new List<Mod>();
            var loaded = mods.Where(m => m.loaded_mod_data?.dlls != null).Select(m => Json.Obj(
                ("mod", m.staticID),
                ("dlls", m.loaded_mod_data.dlls.Select(a => a.GetName().Name).ToList()),
                ("boot_mvid", BootOf(m)?.ManifestModule.ModuleVersionId.ToString()))).ToList();
            return Json.Obj(("ok", true), ("host", LiveDevMod.Version), ("staging", stagingRoot), ("log", LiveLog.FilePath),
                ("tracked", tracked), ("loaded", loaded));
        }

        /// <summary>The boot assembly: the tracked one once a reload has happened (KMod's dlls then
        /// also hold the active copy), otherwise KMod's only DLL for the mod.</summary>
        private static Assembly BootOf(Mod m)
        {
            if (states.TryGetValue(m.staticID, out ModState st))
                return st.Boot;
            ICollection<Assembly> dlls = m.loaded_mod_data?.dlls;
            return dlls != null && dlls.Count == 1 ? dlls.First() : null;
        }

        public static Json.Raw ListPatches(string staticId)
        {
            var rows = new List<Json.Raw>();
            foreach (MethodBase m in Harmony.GetAllPatchedMethods())
            {
                Patches info = Harmony.GetPatchInfo(m);
                if (info == null) continue;
                IEnumerable<(string kind, Patch p)> all =
                    info.Prefixes.Select(p => ("prefix", p))
                    .Concat(info.Postfixes.Select(p => ("postfix", p)))
                    .Concat(info.Transpilers.Select(p => ("transpiler", p)))
                    .Concat(info.Finalizers.Select(p => ("finalizer", p)));
                foreach ((string kind, Patch p) in all)
                {
                    if (staticId != null && p.owner != staticId) continue;
                    bool redirect = kind == "transpiler" && p.PatchMethod.DeclaringType == typeof(Reloader) && p.PatchMethod.Name == nameof(Splice);
                    rows.Add(Json.Obj(
                        ("original", m.DeclaringType?.FullName + "." + m.Name),
                        ("kind", redirect ? "redirect" : kind),
                        ("clone", redirect && splices.TryGetValue(m, out MethodInfo c) ? c.DeclaringType?.Assembly.GetName().Name + ":" + c.Name : null),
                        ("owner", p.owner),
                        ("patch", p.PatchMethod.DeclaringType?.FullName + "." + p.PatchMethod.Name),
                        ("assembly", p.PatchMethod.DeclaringType?.Assembly.GetName().Name)));
                }
            }
            return Json.Obj(("ok", true), ("count", rows.Count), ("patches", rows));
        }

        public static Json.Raw Assemblies()
        {
            var rows = states.Values.SelectMany(s => s.History.Select(h => (object)h)).ToList();
            return Json.Obj(("ok", true),
                ("mods", states.Values.Select(s => Json.Obj(("mod", s.StaticId), ("boot", s.Boot.GetName().Name),
                    ("active", s.Active.GetName().Name), ("leaked", s.Leaked))).ToList()),
                ("history", rows));
        }
    }
}
