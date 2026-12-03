using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace OniLiveDev.Code
{
    /// <summary>
    /// Applies project edits to methods, constructors and properties of shared game components.
    /// Each livedev-code/&lt;Id&gt;/game/&lt;Type&gt;.&lt;Member&gt;.cs file contains a key/type/mode header and one member.
    /// Build reconstructs the type in KStudioShadow_&lt;Id&gt;, replaces unedited bodies with throw null,
    /// and marks edited bodies with P8Edit(k). CS0122 sites are rewritten to KleiAccess accessors before retrying.
    /// The loaded shadow's operands map back to game types and members by name and mapped parameter types.
    /// Unmapped lambda, local-function, iterator or async helper classes are refused.
    /// One transpiler chains project entries: prefab-gated entries first, the original body last;
    /// an all-buildings entry has no gate and ends the chain. Build replaces a project's entries and patches again.
    /// Old shadow assemblies stay loaded. Mode defaults to only-my-building for Unity component instance methods;
    /// all-buildings is selected in the header. The shadow DLL, symbols and game.txt in bin/game/ reapply at boot
    /// without Roslyn, including on stock Mono. Reconstructed game source stays in the project.
    /// </summary>
    public static class CodeGame
    {
        public const string Dir = "game";
        public const string Owner = "OniLiveDev/studio-code";
        public const string MineMode = "only-my-building", AllMode = "all-buildings";
        private const string Ns = "KStudioShadow_";
        private const string Attr = "P8EditAttribute";

        public static string DirOf(string modRoot, string id) => Path.Combine(CodeClone.DirOf(modRoot, id), Dir);

        public static string BinOf(string modRoot, string id) => Path.Combine(CodeBuild.BinDir(modRoot, id), Dir);

        /// <summary>The project's game-code edit files, sorted.</summary>
        public static List<string> Files(string modRoot, string id)
        {
            var list = new List<string>();
            string dir = DirOf(modRoot, id);
            if (!Directory.Exists(dir)) return list;
            list.AddRange(Directory.GetFiles(dir, "*.cs"));
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        public static bool IsEdit(string path) =>
            path != null && string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), Dir, StringComparison.Ordinal);

        // ---- edit files --------------------------------------------------------------------------------------------

        public sealed class Member { public string Key, Label; public int Start, Length; }

        /// <summary>The editable members of a reconstructed type text (methods, constructors, properties with bodies; not
        /// generic, not in a generic type), or an empty list where CodeLib.CanCompile finds Roslyn unusable.</summary>
        public static List<Member> MembersOf(string text)
        {
            var list = new List<Member>();
            if (!CodeLib.CanCompile || text == null) return list;
            CodeLib.Install();
            var keys = new List<string>();
            var labels = new List<string>();
            var starts = new List<int>();
            var lengths = new List<int>();
            CodeLibGame.Members(text, keys, labels, starts, lengths);
            for (int i = 0; i < keys.Count; i++) list.Add(new Member { Key = keys[i], Label = labels[i], Start = starts[i], Length = lengths[i] });
            return list;
        }

        /// <summary>Writes the edit file for member <paramref name="m"/> of game type <paramref name="top"/> (reconstructed
        /// <paramref name="text"/>), or returns the existing one with the same key. Null and why on failure.</summary>
        public static string MakeEdit(string modRoot, string id, Type top, string text, Member m, out string why)
        {
            why = null;
            foreach (string f in Files(modRoot, id))
            {
                Edit e = Read(f, out string _);
                if (e != null && e.Type == top.FullName && e.Key == m.Key) return f;
            }
            string dir = DirOf(modRoot, id);
            string stem = top.Name + "." + Safe(m.Label);
            string path = Path.Combine(dir, stem + ".cs");
            for (int n = 2; File.Exists(path); n++) path = Path.Combine(dir, stem + "_" + n + ".cs");
            string body = Dedent(text.Substring(m.Start, m.Length));
            var sb = new StringBuilder();
            sb.Append("// ").Append(id).Append(" edits the game's ").Append(top.Name).Append('.').Append(m.Label)
              .Append(" (studio building code): reconstructed locally, stays in this project.\n");
            sb.Append("// key: ").Append(m.Key).Append('\n');
            sb.Append("// type: ").Append(top.FullName).Append(", ").Append(top.Assembly.GetName().Name).Append('\n');
            sb.Append("// mode: ").Append(MineMode).Append("   (or ").Append(AllMode).Append(": every building that uses ").Append(top.Name).Append(")\n");
            sb.Append("// Edit the body below, then Build: it runs at once. The signature stays as it is (v1 replaces bodies only).\n");
            sb.Append(body).Append('\n');
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(path, sb.ToString());
            }
            catch (Exception e) { why = "write " + path + ": " + e.Message; return null; }
            LiveLog.Write("studio code: game edit " + id + " " + top.Name + " " + m.Key + " -> " + path);
            return path;
        }

        private static string Safe(string label)
        {
            var sb = new StringBuilder();
            foreach (char c in label)
            {
                if (char.IsLetterOrDigit(c) || c == '_' || c == '.') sb.Append(c);
                else if (c == '(' || c == ',' || c == ' ') { if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_'); }
            }
            string s = sb.ToString().TrimEnd('_');
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }

        /// <summary>The member text with the indentation of its first line removed from every line.</summary>
        private static string Dedent(string member)
        {
            string[] lines = member.Replace("\r\n", "\n").Split('\n');
            int cut = int.MaxValue;
            for (int i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim().Length == 0) continue;
                int n = 0;
                while (n < lines[i].Length && lines[i][n] == ' ') n++;
                cut = Math.Min(cut, n);
            }
            if (cut == int.MaxValue) cut = 0;
            var sb = new StringBuilder(lines[0].TrimStart());
            for (int i = 1; i < lines.Length; i++) sb.Append('\n').Append(lines[i].Length >= cut ? lines[i].Substring(cut) : lines[i].TrimStart());
            return sb.ToString();
        }

        /// <summary>One edit file as Build reads it.</summary>
        public sealed class Edit
        {
            public string Path, Key, Type, Asm, Mode, Body;
            public int BodyLine; // 1-based line of the file where Body starts
        }

        /// <summary>Reads an edit file: the "// key:", "// type:" and "// mode:" header lines, then the member text.</summary>
        public static Edit Read(string path, out string why)
        {
            why = null;
            string[] lines;
            try { lines = File.ReadAllText(path).Replace("\r\n", "\n").Split('\n'); }
            catch (Exception e) { why = "read " + path + ": " + e.Message; return null; }
            var e2 = new Edit { Path = path, Mode = MineMode };
            int i = 0;
            for (; i < lines.Length; i++)
            {
                string l = lines[i].Trim();
                if (!l.StartsWith("//", StringComparison.Ordinal)) break;
                l = l.Substring(2).Trim();
                if (l.StartsWith("key:", StringComparison.Ordinal)) e2.Key = l.Substring(4).Trim();
                else if (l.StartsWith("type:", StringComparison.Ordinal))
                {
                    string t = l.Substring(5).Trim();
                    int c = t.IndexOf(',');
                    e2.Type = (c < 0 ? t : t.Substring(0, c)).Trim();
                    e2.Asm = c < 0 ? null : t.Substring(c + 1).Trim();
                }
                else if (l.StartsWith("mode:", StringComparison.Ordinal))
                {
                    string m = l.Substring(5).Trim();
                    e2.Mode = m.StartsWith(AllMode, StringComparison.Ordinal) ? AllMode : MineMode;
                }
            }
            if (e2.Key == null || e2.Type == null) { why = System.IO.Path.GetFileName(path) + ": missing key or type header line"; return null; }
            e2.BodyLine = i + 1;
            e2.Body = string.Join("\n", lines, i, lines.Length - i).TrimEnd();
            if (e2.Body.Length == 0) { why = System.IO.Path.GetFileName(path) + ": no member text under the header"; return null; }
            return e2;
        }

        // ---- Build: inputs (main thread), shadow compile (worker), apply (main thread) ---------------------------------

        /// <summary>One game type's edits and its reconstructed text, read on the main thread.</summary>
        public sealed class Input
        {
            public Type Top;
            public string Text;
            public List<Edit> Edits = new List<Edit>();
        }

        public sealed class Inputs
        {
            public string Id, ModRoot;
            public List<Input> Types = new List<Input>();
            public List<CodeBuild.Diag> Diags = new List<CodeBuild.Diag>(); // refusals found while reading
        }

        /// <summary>The project's edit files grouped by game type with each type's text (none: no types, so a Build after
        /// the last edit file is deleted puts the game's code back).</summary>
        public static Inputs Read(string modRoot, string id)
        {
            List<string> files = Files(modRoot, id);
            var r = new Inputs { Id = id, ModRoot = modRoot };
            foreach (string f in files)
            {
                Edit e = Read(f, out string why);
                if (e == null) { r.Diags.Add(Refuse(f, 1, why)); continue; }
                Type t = AccessTools.TypeByName(e.Type);
                if (t == null) { r.Diags.Add(Refuse(f, 1, "no game type " + e.Type)); continue; }
                if (t.Namespace != null || t.DeclaringType != null || t.IsGenericTypeDefinition)
                { r.Diags.Add(Refuse(f, 1, e.Type + ": v1 edits top-level, non-generic types of the global namespace")); continue; }
                Input input = r.Types.Find(x => x.Top == t);
                if (input == null)
                {
                    string text = CodeSource.Of(t, out string dwhy, out long _);
                    if (text == null) { r.Diags.Add(Refuse(f, 1, "read source " + t.Name + ": " + dwhy)); continue; }
                    input = new Input { Top = t, Text = text };
                    r.Types.Add(input);
                }
                if (input.Edits.Exists(x => x.Key == e.Key)) { r.Diags.Add(Refuse(f, 1, "a second edit file for " + e.Key + ": the first one is built")); continue; }
                input.Edits.Add(e);
            }
            return r;
        }

        internal static CodeBuild.Diag Refuse(string path, int line, string why) =>
            new CodeBuild.Diag { File = path != null ? Path.GetFileName(path) : null, Line = line, Col = 1, Error = true, Id = "P8", Message = why };

        /// <summary>One game type's compiled shadow.</summary>
        public sealed class Shadow
        {
            public Type Top;
            public string Ns, Name;
            public byte[] Dll, Pdb;
            public List<Edit> Edits;
        }

        public sealed class Plan
        {
            public string Id, ModRoot;
            public List<Shadow> Shadows = new List<Shadow>();
            public List<CodeBuild.Diag> Diags = new List<CodeBuild.Diag>();
            public long Ms;
        }

        private static int generation;

        /// <summary>Worker thread: one shadow per game type, compiled (with the KleiAccess rewrite when it needs one).</summary>
        public static Plan Prepare(Inputs inp)
        {
            var w = Stopwatch.StartNew();
            var plan = new Plan { Id = inp.Id, ModRoot = inp.ModRoot };
            plan.Diags.AddRange(inp.Diags);
            foreach (Input t in inp.Types)
            {
                int g = System.Threading.Interlocked.Increment(ref generation);
                string ns = Ns + inp.Id;
                string name = "KStudioShadow." + inp.Id + "." + t.Top.Name + ".g" + g + "." + System.DateTime.Now.ToString("HHmmss");
                string file = t.Top.Name + ".shadow.cs";
                var keys = new string[t.Edits.Count];
                var bodies = new string[t.Edits.Count];
                for (int k = 0; k < keys.Length; k++) { keys[k] = t.Edits[k].Key; bodies[k] = t.Edits[k].Body; }
                string why = CodeLibGame.ShadowText(t.Text, keys, bodies, ns, Attr, out string text, out int[] lineOf);
                if (why != null) { plan.Diags.Add(Refuse(t.Edits[0].Path, 1, why)); continue; }
                var diags = new List<CodeBuild.Diag>();
                bool ok = CodeLibBuild.Compile(name, new[] { file }, new[] { text }, diags, out byte[] dll, out byte[] pdb);
                if (!ok && diags.Exists(d => d.Id == "CS0122"))
                {
                    var notes = new List<string>();
                    CodeLibAccess.Fix(ns, new[] { file }, new[] { text }, CodeLibClone.Refs(), out string[] fixedTexts, out string access, notes, out long _);
                    if (access != null)
                    {
                        // The transplanted IL lives in the game's method, another assembly: the accessors must be public.
                        access = access.Replace("internal static class KleiAccess", "public static class KleiAccess").Replace("        internal ", "        public ");
                        string t2 = fixedTexts[0] ?? text;
                        diags.Clear();
                        ok = CodeLibBuild.Compile(name, new[] { file, CodeLibAccess.FileName }, new[] { t2, access }, diags, out dll, out pdb);
                        if (fixedTexts[0] != null) { text = t2; lineOf = CodeLibGame.LinesOf(text, Attr, keys.Length); }
                    }
                }
                foreach (CodeBuild.Diag d in diags) plan.Diags.Add(MapDiag(d, file, t, lineOf));
                if (!ok || dll == null) continue;
                plan.Shadows.Add(new Shadow { Top = t.Top, Ns = ns, Name = name, Dll = dll, Pdb = pdb, Edits = t.Edits });
            }
            plan.Ms = w.ElapsedMilliseconds;
            return plan;
        }

        /// <summary>A shadow diagnostic inside an edited body is put on its edit file's line; any other names the shadow.</summary>
        private static CodeBuild.Diag MapDiag(CodeBuild.Diag d, string file, Input t, int[] lineOf)
        {
            if (d.File != file || lineOf == null) { if (d.File == file) d.File = null; d.Message = t.Top.Name + " shadow: " + d.Message; return d; }
            for (int k = 0; k < t.Edits.Count; k++)
            {
                int first = lineOf[k];
                int n = t.Edits[k].Body.Split('\n').Length;
                if (first <= 0 || d.Line < first || d.Line >= first + n) continue;
                d.Line = d.Line - first + t.Edits[k].BodyLine;
                d.File = Path.GetFileName(t.Edits[k].Path);
                return d;
            }
            d.File = null;
            d.Message = t.Top.Name + " shadow (outside the edited bodies, line " + d.Line + "): " + d.Message;
            return d;
        }

        // ---- apply (main thread): the transplant table and the one transpiler -------------------------------------------

        private sealed class Entry
        {
            public string Project, Key;
            public int Gate = -1;       // index in gates, -1 = all buildings
            public MethodBase Shadow;
            public Assembly ShadowAsm;
            public string ShadowNs;
            public Type GameTop;
        }

        private static readonly Dictionary<string, MethodBase> originals = new Dictionary<string, MethodBase>();
        private static readonly Dictionary<string, List<Entry>> table = new Dictionary<string, List<Entry>>();
        private static readonly List<Tag> gates = new List<Tag>();
        private static Harmony harmony;

        private static string KeyOf(MethodBase m) => m.DeclaringType.FullName + "::" + m;

        /// <summary>Main thread: loads each shadow, maps and checks every edited member, then replaces this project's
        /// entries and patches the methods they touch. Refusals go to <paramref name="diags"/>. Returns the result line.</summary>
        public static string Apply(Plan plan, List<CodeBuild.Diag> diags)
        {
            bool had = table.Values.Any(l => l.Exists(x => x.Project == plan.Id)) || File.Exists(Path.Combine(BinOf(plan.ModRoot, plan.Id), "game.txt"));
            if (plan.Shadows.Count == 0 && plan.Diags.Count == 0 && !had) return null; // a project that never edited game code
            diags.AddRange(plan.Diags);
            int errors = plan.Diags.Count(d => d.Error);
            // As a failed build keeps the last good dll, a failed game-code build keeps the edits that are live now.
            if (errors > 0) return "game code: " + errors + " error(s), the live game-code edits stay as they were";
            var fresh = new List<Entry>();
            var refused = new List<CodeBuild.Diag>();
            foreach (Shadow s in plan.Shadows)
            {
                Assembly asm;
                try { asm = Assembly.Load(s.Dll, s.Pdb); }
                catch (Exception e) { refused.Add(Refuse(s.Edits[0].Path, 1, "load " + s.Name + ": " + e.Message)); continue; }
                Collect(plan.Id, asm, s.Ns, s.Top, s.Edits, fresh, refused);
            }
            diags.AddRange(refused);
            if (refused.Count > 0) return "game code: " + refused.Count + " edit(s) refused (v1 rules, see the list), the live game-code edits stay as they were";
            string line = Install(plan.Id, fresh, diags);
            Persist(plan, fresh.Count);
            return "game code: " + line + (plan.Shadows.Count > 0 ? " (shadow compile " + plan.Ms + " ms)" : "");
        }

        /// <summary>The entries of one loaded shadow: each [P8Edit(k)] member mapped to the game's and checked.</summary>
        private static void Collect(string id, Assembly asm, string ns, Type top, List<Edit> edits, List<Entry> fresh, List<CodeBuild.Diag> diags)
        {
            Type st = asm.GetType(ns + "." + top.Name);
            if (st == null) { diags.Add(Refuse(edits[0].Path, 1, "no " + top.Name + " in the shadow")); return; }
            var found = new bool[edits.Count];
            foreach (Type t in Nest(st))
            {
                const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                var members = new List<MethodBase>();
                var marks = new List<int>();
                foreach (MethodBase m in t.GetMethods(all).Cast<MethodBase>().Concat(t.GetConstructors(all)))
                {
                    int k = Mark(m.GetCustomAttributesData());
                    if (k >= 0) { members.Add(m); marks.Add(k); }
                }
                foreach (PropertyInfo p in t.GetProperties(all))
                {
                    int k = Mark(p.GetCustomAttributesData());
                    if (k < 0) continue;
                    foreach (MethodInfo a in p.GetAccessors(true)) { members.Add(a); marks.Add(k); }
                }
                for (int i = 0; i < members.Count; i++)
                {
                    int k = marks[i];
                    if (k >= edits.Count) continue;
                    found[k] = true;
                    Entry e = Check(id, asm, ns, top, members[i], edits[k], diags);
                    if (e != null) fresh.Add(e);
                }
            }
            for (int k = 0; k < edits.Count; k++)
                if (!found[k]) diags.Add(Refuse(edits[k].Path, edits[k].BodyLine, "the compiled shadow has no member for " + edits[k].Key));
        }

        private static IEnumerable<Type> Nest(Type t)
        {
            yield return t;
            foreach (Type n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                foreach (Type x in Nest(n)) yield return x;
        }

        private static int Mark(IList<CustomAttributeData> attrs)
        {
            foreach (CustomAttributeData a in attrs)
                if (a.AttributeType.Name == Attr && a.ConstructorArguments.Count == 1 && a.ConstructorArguments[0].Value is int k) return k;
            return -1;
        }

        /// <summary>The v1 refusals (scope section 4) for one shadow member; null with a row in diags, else its entry.</summary>
        private static Entry Check(string id, Assembly asm, string ns, Type top, MethodBase sm, Edit edit, List<CodeBuild.Diag> diags)
        {
            string at = edit.Key + ": ";
            var e = new Entry { Project = id, Key = edit.Key, Shadow = sm, ShadowAsm = asm, ShadowNs = ns, GameTop = top };
            string why = null;
            MethodBase gm = null;
            try
            {
                if (sm.IsGenericMethodDefinition || sm.DeclaringType.ContainsGenericParameters) why = "generic methods and members of generic types are v2";
                else if (sm.IsDefined(typeof(IteratorStateMachineAttribute), false) || sm.IsDefined(typeof(AsyncStateMachineAttribute), false))
                    why = "an iterator (yield) or async body is v2: its state machine class lives in the shadow";
                else if ((gm = MapMember(sm, e)) == null) why = "the game's " + top.Name + " has no member with this signature: v1 replaces bodies only, keep the signature";
                else if (gm.IsAbstract) why = "abstract: no body to replace";
                else if (sm.IsStatic != gm.IsStatic) why = "static on one side only";
                else if ((gm.MethodImplementationFlags & MethodImplAttributes.InternalCall) != 0 || (gm.Attributes & MethodAttributes.PinvokeImpl) != 0) why = "extern: Harmony cannot patch it";
                else if (edit.Mode == MineMode && (gm.IsStatic || gm.DeclaringType.IsValueType || !typeof(Component).IsAssignableFrom(gm.DeclaringType)))
                    why = "only-my-building needs an instance method of a Unity component (" + gm.DeclaringType.Name + " is not one, or the member is static): set \"// mode: " + AllMode + "\"";
                else
                {
                    // Map every operand now, so a body the transpiler could not emit is refused before anything is patched.
                    foreach (CodeInstruction ci in PatchProcessor.GetOriginalInstructions(sm)) Map(ci.operand, e);
                }
            }
            catch (Refusal r) { why = r.Message; }
            catch (Exception x) { why = x.GetType().Name + ": " + x.Message; }
            if (why != null) { diags.Add(Refuse(edit.Path, edit.BodyLine, at + why)); return null; }
            originals[KeyOf(gm)] = gm;
            e.Key = KeyOf(gm);
            if (edit.Mode == MineMode)
            {
                int g = gates.IndexOf(new Tag(id));
                if (g < 0) { gates.Add(new Tag(id)); g = gates.Count - 1; }
                e.Gate = g;
            }
            return e;
        }

        private sealed class Refusal : Exception { public Refusal(string m) : base(m) { } }

        /// <summary>Replaces <paramref name="id"/>'s entries by <paramref name="fresh"/> and re-patches each method either touches.</summary>
        private static string Install(string id, List<Entry> fresh, List<CodeBuild.Diag> diags)
        {
            if (harmony == null) harmony = new Harmony(Owner);
            var touched = new HashSet<string>();
            foreach (KeyValuePair<string, List<Entry>> kv in table)
                if (kv.Value.RemoveAll(x => x.Project == id) > 0) touched.Add(kv.Key);
            foreach (Entry e in fresh)
            {
                if (!table.TryGetValue(e.Key, out List<Entry> list)) table[e.Key] = list = new List<Entry>();
                list.Add(e);
                touched.Add(e.Key);
            }
            int patched = 0, removed = 0;
            MethodInfo tp = AccessTools.Method(typeof(CodeGame), nameof(Transpile));
            foreach (string key in touched)
            {
                MethodBase gm = originals[key];
                List<Entry> list = table[key];
                list.Sort((a, b) => (a.Gate < 0).CompareTo(b.Gate < 0)); // gated entries first, an all-buildings one last
                try
                {
                    Patches info = Harmony.GetPatchInfo(gm);
                    if (info != null && info.Transpilers.Any(p => p.owner == Owner)) harmony.Unpatch(gm, tp);
                    if (list.Count == 0) { removed++; continue; }
                    harmony.Patch(gm, transpiler: new HarmonyMethod(tp));
                    patched++;
                }
                catch (Exception x)
                {
                    // A body the JIT or Harmony refuses: this project's entry leaves the table, the rest patch again.
                    string msg = (x.InnerException ?? x).GetType().Name + ": " + (x.InnerException ?? x).Message;
                    LiveLog.Write("studio code: game patch " + key + ": " + x);
                    List<Entry> mine = list.FindAll(y => y.Project == id);
                    list.RemoveAll(y => y.Project == id);
                    foreach (Entry m in mine) diags.Add(Refuse(null, 0, m.Shadow.Name + ": Harmony refused the patch: " + msg));
                    try { if (list.Count > 0) harmony.Patch(gm, transpiler: new HarmonyMethod(tp)); }
                    catch (Exception y) { LiveLog.Write("studio code: game re-patch " + key + ": " + y); list.Clear(); }
                }
            }
            int mineN = fresh.Count(e => e.Gate >= 0), allN = fresh.Count - mineN;
            string line = fresh.Count == 0 && removed == 0 ? "no game code edit applied"
                : fresh.Count + " game member(s) live (" + mineN + " only " + id + ", " + allN + " all buildings), " + patched + " method(s) patched"
                  + (removed > 0 ? ", " + removed + " restored" : "");
            LiveLog.Write("studio code: game code " + id + ": " + line + "; " + string.Join(", ", fresh.Select(e => e.Key + (e.Gate >= 0 ? " [" + id + "]" : " [all]"))));
            return line;
        }

        /// <summary>The one transpiler on every edited game method: per entry, gated ones first, "if mine, the shadow body",
        /// then the original instructions (unless an all-buildings entry ended the chain).</summary>
        private static IEnumerable<CodeInstruction> Transpile(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase original)
        {
            if (!table.TryGetValue(KeyOf(original), out List<Entry> list) || list.Count == 0) return instructions;
            var outp = new List<CodeInstruction>();
            MethodInfo mine = AccessTools.Method(typeof(CodeGame), nameof(Mine));
            Label? pending = null;
            void Add(CodeInstruction ci)
            {
                if (pending.HasValue) { ci.labels.Add(pending.Value); pending = null; }
                outp.Add(ci);
            }
            foreach (Entry e in list)
            {
                if (e.Gate >= 0)
                {
                    Label next = generator.DefineLabel();
                    Add(new CodeInstruction(OpCodes.Ldarg_0));
                    Add(new CodeInstruction(OpCodes.Ldc_I4, e.Gate));
                    Add(new CodeInstruction(OpCodes.Call, mine));
                    Add(new CodeInstruction(OpCodes.Brfalse, next));
                    foreach (CodeInstruction ci in PatchProcessor.GetOriginalInstructions(e.Shadow, generator)) { ci.operand = Map(ci.operand, e); Add(ci); }
                    pending = next;
                    continue;
                }
                foreach (CodeInstruction ci in PatchProcessor.GetOriginalInstructions(e.Shadow, generator)) { ci.operand = Map(ci.operand, e); Add(ci); }
                return outp; // all buildings: the original body is not reached
            }
            foreach (CodeInstruction ci in instructions) Add(ci);
            return outp;
        }

        private static readonly Dictionary<int, Tag> tagOf = new Dictionary<int, Tag>();

        /// <summary>The gate: true when <paramref name="o"/> is a component of a building whose prefab is gate <paramref name="k"/>'s.</summary>
        public static bool Mine(object o, int k)
        {
            try
            {
                if (!(o is Component c) || c == null || k < 0 || k >= gates.Count) return false;
                int id = c.GetInstanceID();
                Tag t;
                lock (tagOf)
                {
                    if (!tagOf.TryGetValue(id, out t))
                    {
                        KPrefabID p = c.GetComponent<KPrefabID>();
                        if (p == null) return false;
                        t = p.PrefabTag;
                        if (!t.IsValid) return false;
                        tagOf[id] = t;
                    }
                }
                return t == gates[k];
            }
            catch (Exception) { return false; } // off the main thread GetComponent throws: the original runs
        }

        // ---- operand map: shadow types and members back to the game's -------------------------

        private static object Map(object operand, Entry e)
        {
            switch (operand)
            {
                case Type t: return MapType(t, e);
                case FieldInfo f: return MapField(f, e);
                case MethodBase m: return MapMember(m, e) ?? throw new Refusal("the game has no " + m.DeclaringType?.Name + "." + m.Name + " with these parameters");
                default: return operand;
            }
        }

        private static bool InShadow(Type t, Entry e) => t != null && t.Assembly == e.ShadowAsm;

        /// <summary>True for the shadow's own helpers the game method may call as they are (KleiAccess, array init data).</summary>
        private static bool Keep(Type t)
        {
            Type top = t;
            while (top.DeclaringType != null) top = top.DeclaringType;
            return top.Name == "KleiAccess" || top.Name.StartsWith("<PrivateImplementationDetails>", StringComparison.Ordinal);
        }

        private static Type MapType(Type t, Entry e)
        {
            if (t == null) return null;
            if (t.IsByRef) return MapType(t.GetElementType(), e).MakeByRefType();
            if (t.IsPointer) return MapType(t.GetElementType(), e).MakePointerType();
            if (t.IsArray)
            {
                Type el = MapType(t.GetElementType(), e);
                if (el == t.GetElementType()) return t;
                return t.GetArrayRank() == 1 && t.Name.EndsWith("[]", StringComparison.Ordinal) ? el.MakeArrayType() : el.MakeArrayType(t.GetArrayRank());
            }
            if (t.IsGenericType && !t.IsGenericTypeDefinition)
            {
                Type def = MapType(t.GetGenericTypeDefinition(), e);
                Type[] args = t.GetGenericArguments();
                bool changed = def != t.GetGenericTypeDefinition();
                for (int i = 0; i < args.Length; i++) { Type a = MapType(args[i], e); changed |= a != args[i]; args[i] = a; }
                return changed ? def.MakeGenericType(args) : t;
            }
            if (t.IsGenericParameter || !InShadow(t, e) || Keep(t)) return t;
            if (t.Name.IndexOf('<') >= 0 || (t.DeclaringType != null && t.FullName.IndexOf('<') >= 0))
                throw new Refusal("uses " + t.FullName + ", a compiler-generated class (a lambda, local function, iterator or async body): v2");
            string full = t.FullName;
            string prefix = e.ShadowNs + ".";
            if (!full.StartsWith(prefix, StringComparison.Ordinal)) throw new Refusal("uses " + full + ", which only the shadow has");
            Type g = e.GameTop.Assembly.GetType(full.Substring(prefix.Length));
            return g ?? throw new Refusal("uses " + full + ", which the game's " + e.GameTop.Name + " does not have");
        }

        private static FieldInfo MapField(FieldInfo f, Entry e)
        {
            Type dt = f.DeclaringType;
            if (dt == null) return f;
            Type gt = MapType(dt, e);
            if (gt == dt) return f;
            if (InShadow(dt, e))
                return AccessTools.DeclaredField(gt, f.Name) ?? throw new Refusal("the game's " + gt.Name + " has no field " + f.Name);
            // A field of a generic type built over a shadow type (rare): the same field of the mapped type.
            return gt.GetField(f.Name, BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                   ?? throw new Refusal("no field " + f.Name + " on " + gt.Name);
        }

        private static MethodBase MapMember(MethodBase m, Entry e)
        {
            Type dt = m.DeclaringType;
            if (dt == null) return m;
            Type gt = MapType(dt, e);
            const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            if (!InShadow(dt, e) || Keep(dt))
            {
                if (gt == dt)
                {
                    if (m is MethodInfo mi && mi.IsGenericMethod && !mi.IsGenericMethodDefinition)
                    {
                        Type[] a = mi.GetGenericArguments();
                        bool changed = false;
                        for (int i = 0; i < a.Length; i++) { Type x = MapType(a[i], e); changed |= x != a[i]; a[i] = x; }
                        return changed ? mi.GetGenericMethodDefinition().MakeGenericMethod(a) : m;
                    }
                    return m;
                }
                // A member of a generic type built over a shadow type (List<ShadowNested>.Add): same metadata token on the mapped type.
                foreach (MethodBase x in m.IsConstructor ? (IEnumerable<MethodBase>)gt.GetConstructors(all) : gt.GetMethods(all))
                    if (x.MetadataToken == m.MetadataToken && x.Module == m.Module) return x;
                return null;
            }
            if (m is MethodInfo gmi && gmi.IsGenericMethod) throw new Refusal("calls the generic method " + m.Name + " of the shadow: v2");
            ParameterInfo[] ps = m.GetParameters();
            var types = new Type[ps.Length];
            for (int i = 0; i < ps.Length; i++) types[i] = MapType(ps[i].ParameterType, e);
            if (m.IsConstructor) return gt.GetConstructor(all, null, types, null);
            MethodInfo r = gt.GetMethod(m.Name, all, null, types, null);
            if (r != null && r.ReturnType != MapType(((MethodInfo)m).ReturnType, e)) return null;
            return r;
        }

        // ---- persistence: bin/game/, applied again at the next launch (no Roslyn needed) ----------------------------------

        private static void Persist(Plan plan, int live)
        {
            try
            {
                string bin = BinOf(plan.ModRoot, plan.Id);
                if (Directory.Exists(bin)) foreach (string old in Directory.GetFiles(bin)) File.Delete(old);
                if (live == 0) { if (Directory.Exists(bin)) Directory.Delete(bin); return; } // no edit left: the next launch patches nothing
                Directory.CreateDirectory(bin);
                var sb = new StringBuilder();
                sb.Append("# studio game-code edits of ").Append(plan.Id).Append(": the next launch loads each shadow and patches again\n");
                foreach (Shadow s in plan.Shadows)
                {
                    string stem = s.Top.Name;
                    File.WriteAllBytes(Path.Combine(bin, stem + ".dll"), s.Dll);
                    File.WriteAllBytes(Path.Combine(bin, stem + ".pdb"), s.Pdb);
                    sb.Append("shadow=").Append(stem).Append(".dll|").Append(s.Top.FullName).Append('|').Append(s.Top.Assembly.GetName().Name).Append('|')
                      .Append(s.Ns).Append("|md5 ").Append(CodeBuild.Md5(s.Dll)).Append('\n');
                    for (int k = 0; k < s.Edits.Count; k++)
                        sb.Append("edit=").Append(stem).Append('|').Append(k).Append('|').Append(s.Edits[k].Mode).Append('|').Append(s.Edits[k].Key).Append('\n');
                }
                sb.Append("live=").Append(live).Append('\n');
                sb.Append("built=").Append(System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append('\n');
                File.WriteAllText(Path.Combine(bin, "game.txt"), sb.ToString());
            }
            catch (Exception e) { LiveLog.Write("studio code: game code " + plan.Id + ": bin/game not written: " + e.Message); }
        }

        /// <summary>From LiveDevMod.OnAllModsLoaded: every studio project's bin/game/game.txt loaded and patched again.</summary>
        public static void Boot()
        {
            try
            {
                string work = Path.Combine(KanimStudio.StudioDir(), "work");
                if (!Directory.Exists(work)) return;
                foreach (string project in Directory.GetDirectories(work).OrderBy(p => p, StringComparer.Ordinal))
                {
                    string code = Path.Combine(project, CodeClone.Dir);
                    if (!Directory.Exists(code)) continue;
                    foreach (string dir in Directory.GetDirectories(code).OrderBy(d => d, StringComparer.Ordinal))
                    {
                        string id = Path.GetFileName(dir), bin = BinOf(project, id), txt = Path.Combine(bin, "game.txt");
                        if (!File.Exists(txt)) continue;
                        try { LiveLog.Write("LIVEDEV-GAMECODE " + id + ": " + BootOne(id, bin, txt)); }
                        catch (Exception e) { LiveLog.Write("LIVEDEV-GAMECODE " + id + ": not applied: " + e); }
                    }
                }
            }
            catch (Exception e) { LiveLog.Write("LIVEDEV-GAMECODE boot failed: " + e); }
        }

        private static readonly HashSet<string> replayed = new HashSet<string>();

        // The game-code boot scan at CodeGame.Boot is timing only: replay the same saved edits explicitly live.
        internal static string LoadLive(string modRoot, string id)
        {
            string bin = BinOf(modRoot, id), txt = Path.Combine(bin, "game.txt");
            if (!File.Exists(txt) || replayed.Contains(txt)) return null;
            try { BootOne(id, bin, txt); return null; }
            catch (Exception ex) { return "Game-code replay: " + ex.Message; }
        }

        private static string BootOne(string id, string bin, string txt)
        {
            var fresh = new List<Entry>();
            var diags = new List<CodeBuild.Diag>();
            var shadows = new Dictionary<string, string[]>();
            var edits = new Dictionary<string, List<Edit>>();
            foreach (string raw in File.ReadAllLines(txt))
            {
                if (raw.StartsWith("shadow=", StringComparison.Ordinal))
                {
                    string[] f = raw.Substring(7).Split('|');
                    if (f.Length >= 4) shadows[Path.GetFileNameWithoutExtension(f[0])] = f;
                }
                else if (raw.StartsWith("edit=", StringComparison.Ordinal))
                {
                    string[] f = raw.Substring(5).Split(new[] { '|' }, 4);
                    if (f.Length < 4 || !int.TryParse(f[1], out int k)) continue;
                    if (!edits.TryGetValue(f[0], out List<Edit> list)) edits[f[0]] = list = new List<Edit>();
                    while (list.Count <= k) list.Add(null);
                    list[k] = new Edit { Path = txt, Key = f[3], Mode = f[2] == AllMode ? AllMode : MineMode, BodyLine = 1 };
                }
            }
            foreach (KeyValuePair<string, string[]> kv in shadows)
            {
                string[] f = kv.Value;
                Type top = AccessTools.TypeByName(f[1]);
                if (top == null) { diags.Add(Refuse(txt, 1, "no game type " + f[1])); continue; }
                if (!edits.TryGetValue(kv.Key, out List<Edit> list) || list.Exists(x => x == null)) continue;
                Assembly asm = Assembly.Load(File.ReadAllBytes(Path.Combine(bin, f[0])),
                    File.Exists(Path.Combine(bin, kv.Key + ".pdb")) ? File.ReadAllBytes(Path.Combine(bin, kv.Key + ".pdb")) : null);
                Collect(id, asm, f[3], top, list, fresh, diags);
            }
            string line = Install(id, fresh, diags);
            foreach (CodeBuild.Diag d in diags) LiveLog.Write("LIVEDEV-GAMECODE " + id + ": refused: " + d);
            if (diags.Count > 0) throw new InvalidOperationException(line + "; " + diags.Count + " game-code edits refused");
            replayed.Add(txt);
            return line + (diags.Count > 0 ? "; " + diags.Count + " refused" : "");
        }
    }

    /// <summary>Implements the Roslyn side (the CodeLib rule: Roslyn types only in locals and casts, BCL signatures, no lambdas or
    /// LINQ over Roslyn types): the editable members of a reconstructed type and the shadow text.</summary>
    internal static class CodeLibGame
    {
        /// <summary>Keys, labels and spans of the editable members of <paramref name="text"/> (see CodeGame.MembersOf).</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Members(string text, List<string> keys, List<string> labels, List<int> starts, List<int> lengths)
        {
            var tree = (Microsoft.CodeAnalysis.SyntaxTree)CodeLibBuild.ParseTree("type.cs", text);
            foreach (Microsoft.CodeAnalysis.SyntaxNode n in tree.GetRoot().DescendantNodes())
            {
                string key = KeyOf(n, out string label);
                if (key == null) continue;
                keys.Add(key);
                labels.Add(label);
                starts.Add(n.SpanStart);
                lengths.Add(n.Span.Length);
            }
        }

        /// <summary>The key of an editable member node ("Nested.Path/m:Name(int,float)", "/c:.ctor()", "/p:Name"), or null.</summary>
        private static string KeyOf(Microsoft.CodeAnalysis.SyntaxNode n, out string label)
        {
            label = null;
            string kind, name, pars = "";
            if (n is Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax m)
            {
                if ((m.Body == null && m.ExpressionBody == null) || m.TypeParameterList != null) return null;
                kind = "m"; name = m.Identifier.ValueText; pars = Params(m.ParameterList);
            }
            else if (n is Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax c)
            {
                if (c.Body == null && c.ExpressionBody == null) return null;
                bool isStatic = false;
                foreach (Microsoft.CodeAnalysis.SyntaxToken t in c.Modifiers) if (t.ValueText == "static") isStatic = true;
                kind = "c"; name = isStatic ? ".cctor" : ".ctor"; pars = Params(c.ParameterList);
            }
            else if (n is Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax p)
            {
                bool body = p.ExpressionBody != null;
                if (p.AccessorList != null)
                    foreach (Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax a in p.AccessorList.Accessors)
                        if (a.Body != null || a.ExpressionBody != null) body = true;
                if (!body) return null;
                kind = "p"; name = p.Identifier.ValueText;
            }
            else return null;
            string path = Path(n, out bool generic);
            if (generic || path == null) return null;
            label = (path.Length > 0 ? path + "." : "") + (kind == "p" ? "property " + name : (kind == "c" ? (name == ".cctor" ? "static constructor" : "constructor") : name) + pars);
            return path + "/" + kind + ":" + name + pars;
        }

        /// <summary>The nested type path below the outermost type ("" for its own members), or null outside any type.</summary>
        private static string Path(Microsoft.CodeAnalysis.SyntaxNode n, out bool generic)
        {
            generic = false;
            var names = new List<string>();
            for (Microsoft.CodeAnalysis.SyntaxNode a = n.Parent; a != null; a = a.Parent)
            {
                if (!(a is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax t)) continue;
                if (t.TypeParameterList != null) generic = true;
                names.Insert(0, t.Identifier.ValueText);
            }
            if (names.Count == 0) return null;
            names.RemoveAt(0);
            return string.Join(".", names.ToArray());
        }

        private static string Params(Microsoft.CodeAnalysis.CSharp.Syntax.ParameterListSyntax pl)
        {
            var sb = new StringBuilder("(");
            for (int i = 0; i < pl.Parameters.Count; i++)
            {
                Microsoft.CodeAnalysis.CSharp.Syntax.ParameterSyntax p = pl.Parameters[i];
                if (i > 0) sb.Append(',');
                foreach (Microsoft.CodeAnalysis.SyntaxToken t in p.Modifiers) sb.Append(t.ValueText).Append(' ');
                if (p.Type != null) sb.Append(Squeeze(p.Type.ToString()));
            }
            return sb.Append(')').ToString();
        }

        private static string Squeeze(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s) if (!char.IsWhiteSpace(ch)) sb.Append(ch);
            return sb.ToString();
        }

        private struct Cut { public int Start, Length; public string Text; }

        /// <summary>The shadow text: <paramref name="text"/> in namespace <paramref name="ns"/>, the members keyed
        /// <paramref name="keys"/> replaced by <paramref name="bodies"/> marked [attr(k)], every other body "throw null".
        /// <paramref name="lineOf"/>[k] is the 1-based shadow line where body k starts. Returns why not, else null.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static string ShadowText(string text, string[] keys, string[] bodies, string ns, string attr, out string shadow, out int[] lineOf)
        {
            shadow = null; lineOf = null;
            var tree = (Microsoft.CodeAnalysis.SyntaxTree)CodeLibBuild.ParseTree("type.cs", text);
            var cuts = new List<Cut>();
            var done = new bool[keys.Length];
            int lastEnd = -1;
            foreach (Microsoft.CodeAnalysis.SyntaxNode n in tree.GetRoot().DescendantNodes())
            {
                if (n.SpanStart < lastEnd) continue;
                string key = KeyOf(n, out string _);
                int k = key == null ? -1 : Array.IndexOf(keys, key);
                if (k >= 0)
                {
                    cuts.Add(new Cut { Start = n.SpanStart, Length = n.Span.Length, Text = "[" + attr.Replace("Attribute", "") + "(" + k + ")]\n" + bodies[k] });
                    done[k] = true;
                    lastEnd = n.Span.End;
                    continue;
                }
                Microsoft.CodeAnalysis.SyntaxNode body = null, expr = null;
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.BaseMethodDeclarationSyntax b) { body = b.Body; expr = b.ExpressionBody; }
                else if (n is Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax a) { body = a.Body; expr = a.ExpressionBody; }
                else if (n is Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax p) expr = p.ExpressionBody;
                else if (n is Microsoft.CodeAnalysis.CSharp.Syntax.IndexerDeclarationSyntax ix) expr = ix.ExpressionBody;
                if (body != null) { cuts.Add(new Cut { Start = body.SpanStart, Length = body.Span.Length, Text = "{ throw null; }" }); lastEnd = body.Span.End; }
                else if (expr != null) { cuts.Add(new Cut { Start = expr.SpanStart, Length = expr.Span.Length, Text = "=> throw null" }); lastEnd = expr.Span.End; }
            }
            for (int k = 0; k < keys.Length; k++) if (!done[k]) return "the game's type has no member " + keys[k] + " any more (game update?)";
            var sb = new StringBuilder(text.Length + 512);
            sb.Append("namespace ").Append(ns).Append("\n{\n");
            int at = 0;
            for (int i = 0; i < cuts.Count; i++)
            {
                Cut c = cuts[i];
                sb.Append(text, at, c.Start - at).Append(c.Text);
                at = c.Start + c.Length;
            }
            sb.Append(text, at, text.Length - at);
            sb.Append("\n[System.AttributeUsage(System.AttributeTargets.All)] internal sealed class ").Append(attr)
              .Append(" : System.Attribute { public ").Append(attr).Append("(int k) { } }\n}\n");
            shadow = sb.ToString();
            lineOf = LinesOf(shadow, attr, keys.Length);
            return null;
        }

        /// <summary>The 1-based line after each "[attr(k)]" marker line (where edited body k starts), 0 when absent.</summary>
        internal static int[] LinesOf(string shadow, string attr, int count)
        {
            var r = new int[count];
            string a = attr.Replace("Attribute", "");
            for (int k = 0; k < count; k++)
            {
                int i = shadow.IndexOf("[" + a + "(" + k + ")]\n", StringComparison.Ordinal);
                if (i < 0) continue;
                int line = 1;
                for (int j = 0; j < i; j++) if (shadow[j] == '\n') line++;
                r[k] = line + 1;
            }
            return r;
        }
    }
}
